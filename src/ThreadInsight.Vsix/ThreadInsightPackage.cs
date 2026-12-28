// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Task = System.Threading.Tasks.Task;

namespace ThreadInsight.Vsix
{
    /// <summary>
    /// ThreadInsight in Visual Studio: one split button on its toolbar (and in Tools > ThreadInsight;
    /// two toggles before, Hooks and the viewer, which had to be used together).
    /// Start with ThreadInsight (or Start Without Debugging): the hooks in the build of the startup project and the projects it depends on (the active
    /// configuration), set as two properties of their .vcxproj.user through Visual Studio (ThreadInsightEnabled,
    /// ForceImportAfterCppTargets: ThreadInsight.targets) if they are off; then those projects built (rebuilt when the hooks
    /// were just switched on), the viewer opened or brought to the front, the program started (F5). The hooks sleep until a
    /// viewer attaches, so they can stay on.
    /// Its arrow: the same without the debugger (Ctrl+F5); Open Thread::Insight, the viewer alone; Enable or Disable. The
    /// right-click menus of a project and of the solution enable and disable it for just these projects.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid(PackageGuid)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed class ThreadInsightPackage : AsyncPackage
    {
        public const string PackageGuid = "b10b1efe-be9d-4fa6-a593-f7dec5823271";
        static readonly Guid CommandSet = new Guid("d0127271-ee5a-45b8-96b6-0cfbdfd06238");
        const int CmdRun = 0x0102, CmdSwitch = 0x0103, CmdStartNoDebug = 0x0104, CmdOpenViewer = 0x0105,
            CmdProjectOnAll = 0x0110, CmdProjectOn = 0x0111, CmdProjectOffAll = 0x0112, CmdProjectOff = 0x0113, CmdSolutionOn = 0x0114, CmdSolutionOff = 0x0115;
        const string CppProjectKind = "{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}";

        /// <summary>Where the hook runtime and ThreadInsight.targets are installed (fixed: .vcxproj.user files point to it).</summary>
        public static readonly string RuntimeFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThreadInsight", "runtime");
        const string TargetsInUserFile = @"$(LOCALAPPDATA)\ThreadInsight\runtime\ThreadInsight.targets";

        DTE2? _dte;
        OutputWindowPane? _pane;
        System.Diagnostics.Process? _viewer;
        SolutionEvents? _solutionEvents; // kept: its events end with it
        Action<bool>? _afterBuild; // Run: what comes when the build it started is done (true: it succeeded)

        string ExtensionFolder => Path.GetDirectoryName(typeof(ThreadInsightPackage).Assembly.Location)!;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            _dte = await GetServiceAsync(typeof(DTE)) as DTE2;
            InstallRuntime();
            ShowToolbarOnce();
            if (await GetServiceAsync(typeof(SVsSolutionBuildManager)) is IVsSolutionBuildManager builds)
                builds.AdviseUpdateSolutionEvents(new BuildEvents(this), out _);
            ProjectMarks.IsOn = IsOn;
            ProjectMarks.Enabled = () => AllCppProjects().Where(IsOn).Select(t => t.Project.Name).ToList();
            ProjectMarks.Refresh();
            // What is enabled may be different then (AnyOn, the marks).
            _solutionEvents = _dte?.Events.SolutionEvents;
            if (_solutionEvents != null)
            {
                _solutionEvents.Opened += Forget;
                _solutionEvents.AfterClosing += () =>
                {
                    ProjectMarks.Clear();
                    Changed();
                };
                _solutionEvents.ProjectAdded += _ => Changed();
                _solutionEvents.ProjectRemoved += _ => Changed();
            }
            if (await GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commands)
            {
                foreach (var (id, debug) in new[] { (CmdRun, true), (CmdStartNoDebug, false) })
                {
                    var start = new OleMenuCommand((s, e) => Run(debug), new CommandID(CommandSet, id));
                    start.BeforeQueryStatus += (s, e) => start.Enabled = _dte?.Solution?.IsOpen == true && _afterBuild == null; // a click says why it cannot
                    commands.AddCommand(start);
                }
                commands.AddCommand(new OleMenuCommand((s, e) => OpenViewer(), new CommandID(CommandSet, CmdOpenViewer))); // also without a solution
                // One entry that switches: what a click does is its text.
                var turn = new OleMenuCommand((s, e) => Turn(), new CommandID(CommandSet, CmdSwitch));
                turn.BeforeQueryStatus += (s, e) =>
                {
                    turn.Enabled = _dte?.Solution?.IsOpen == true && Idle;
                    turn.Text = AnyOn ? "Disable Thread::Insight" : "Enable Thread::Insight";
                };
                commands.AddCommand(turn);
                AddContextCommands(commands);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                CloseViewer(); // the build events stay advised: the package lives as long as Visual Studio
            base.Dispose(disposing);
        }

        // A build done: Run's next step (only for the build it started; another one in between is refused by Visual Studio).
        sealed class BuildEvents : IVsUpdateSolutionEvents
        {
            readonly ThreadInsightPackage _package;
            public BuildEvents(ThreadInsightPackage package) => _package = package;
            public int UpdateSolution_Begin(ref int pfCancelUpdate) => VSConstants.S_OK;
            public int UpdateSolution_StartUpdate(ref int pfCancelUpdate) => VSConstants.S_OK;
            public int OnActiveProjectCfgChange(IVsHierarchy pIVsHierarchy)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                _package.Changed(); // each configuration has its own switch
                return VSConstants.S_OK;
            }
            public int UpdateSolution_Done(int fSucceeded, int fModified, int fCancelCommand)
            {
                _package.BuildDone(fSucceeded != 0 && fCancelCommand == 0);
                return VSConstants.S_OK;
            }
            public int UpdateSolution_Cancel()
            {
                _package.BuildDone(false);
                return VSConstants.S_OK;
            }
        }

        // Not from inside the build's own Done event: the build counts as running until it returns, and F5 from there was
        // refused ("Cannot start build when another build is active"). After it, once the build manager
        // is idle (at most 10 s).
        void BuildDone(bool succeeded)
        {
            var next = _afterBuild;
            _afterBuild = null;
            if (next == null)
                return;
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                await JoinableTaskFactory.SwitchToMainThreadAsync(alwaysYield: true);
                var builder = (IVsSolutionBuildManager)await GetServiceAsync(typeof(SVsSolutionBuildManager));
                await JoinableTaskFactory.SwitchToMainThreadAsync();
                for (var waited = Stopwatch.StartNew(); waited.ElapsedMilliseconds < 10_000; )
                {
                    if (builder.QueryBuildManagerBusy(out int busy) != VSConstants.S_OK || busy == 0)
                        break;
                    await Task.Delay(50);
                    await JoinableTaskFactory.SwitchToMainThreadAsync();
                }
                next(succeeded);
            });
        }

        // The toolbar is shown at the first load (VS shows an extension's toolbar only when it is ticked in
        // View > Toolbars); later it stays as the user left it (hidden, moved). Again once when its buttons change
        // (ToolbarVersion): Visual Studio hid it after an update that changed them (the split button).
        const int ToolbarVersion = 3;

        void ShowToolbarOnce()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var store = new Microsoft.VisualStudio.Shell.Settings.ShellSettingsManager(this).GetWritableSettingsStore(Microsoft.VisualStudio.Settings.SettingsScope.UserSettings);
                const string collection = "ThreadInsight";
                if (!store.CollectionExists(collection))
                    store.CreateCollection(collection);
                if (store.GetInt32(collection, "ToolbarShown", 0) >= ToolbarVersion)
                    return;
                if (_dte?.CommandBars is Microsoft.VisualStudio.CommandBars.CommandBars bars)
                    bars["Thread::Insight"].Visible = true;
                store.SetInt32(collection, "ToolbarShown", ToolbarVersion);
            }
            catch (Exception e) when (e is COMException || e is ArgumentException || e is InvalidOperationException)
            {
                Log("Thread::Insight: could not show the toolbar: " + e.Message + " (View > Toolbars > Thread::Insight)");
            }
        }

        void Log(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_pane == null && _dte != null)
            {
                foreach (OutputWindowPane p in _dte.ToolWindows.OutputWindow.OutputWindowPanes)
                    if (p.Name == "Thread::Insight")
                        _pane = p;
                _pane ??= _dte.ToolWindows.OutputWindow.OutputWindowPanes.Add("Thread::Insight");
            }
            _pane?.OutputString(text + Environment.NewLine);
        }

        void Show(string text, OLEMSGICON icon = OLEMSGICON.OLEMSGICON_INFO) =>
            VsShellUtilities.ShowMessageBox(this, text, "Thread::Insight", icon, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);

        void AskForDotNet()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Log($"Thread::Insight: not started: the {DotNetRuntime.Name} is not installed ({DotNetRuntime.Installer}).");
            int answer = VsShellUtilities.ShowMessageBox(this, $"Thread::Insight's viewer needs the {DotNetRuntime.Name}, which is not installed on this PC.\n\n" +
                "Download it from Microsoft now (about 60 MB)? Your browser downloads the installer. " +
                "Run it, then try again.", "Thread::Insight",
                OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_YESNO, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            if (answer == 6) // IDYES
                VsShellUtilities.OpenSystemBrowser(DotNetRuntime.Installer);
        }

        // ---- The runtime

        // The extension's runtime to %LOCALAPPDATA%\ThreadInsight\runtime (where the .vcxproj.user files
        // point), when it is missing or older. Null: it is up to date.
        string? InstallRuntime()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string? problem = RuntimeFiles.Install(Path.Combine(ExtensionFolder, "runtime"), RuntimeFolder);
            if (problem != null)
                Log($"Thread::Insight: could not install the runtime to {RuntimeFolder}: {problem}");
            return problem;
        }

        // Before projects are enabled or built with it. False: not up to date, and it can't be replaced (said).
        bool RuntimeReady()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (InstallRuntime() is not string problem)
                return true;
            Show($"Thread::Insight's own files could not be updated: {problem}\n\nClose the program that uses them, then try again. The files are in {RuntimeFolder}.", OLEMSGICON.OLEMSGICON_WARNING);
            return false;
        }

        // ---- Which projects have it (the hooks in their build)

        sealed class Target
        {
            public Project Project = null!;
            public IVsHierarchy Hierarchy = null!;
            public IVsBuildPropertyStorage Storage = null!;
            public string Configuration = "";
        }

        // The startup projects, by their unique names.
        List<string> StartupProjects()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return (_dte?.Solution?.SolutionBuild?.StartupProjects as object[])?.OfType<string>().ToList() ?? new List<string>();
        }

        // The startup project, then the projects it depends on. Several startup projects: the first one whose calls can be shown
        // (the others may be a service in another language, a Release build, a DLL), before it one with projects that the user
        // enabled by hand.
        List<Target> Targets(out string? problem)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            problem = null;
            if (_dte?.Solution == null || !_dte.Solution.IsOpen)
            {
                problem = "No solution is open.";
                return new List<Target>();
            }
            var startup = StartupProjects();
            if (startup.Count == 0)
                problem = "The solution has no startup project.";
            var able = new List<List<Target>>();
            foreach (string name in startup)
            {
                var targets = WithDependencies(name, out string? why);
                if (why == null && targets.Count > 0)
                    able.Add(targets);
                problem ??= why;
            }
            if (able.Count == 0)
                return new List<Target>();
            problem = null;
            if (able.Count == 1)
                return able[0];
            // (One that needs an enabled static library and has no runtime yet gets it at this start, see Settle: it was not
            // loaded, or did not need the library, when that one was enabled.)
            var programs = able.Where(IsProgram).ToList();
            return programs.FirstOrDefault(p => p.Any(t => IsOn(t) && Get(t, ByHand) == "true") && (HasRuntime(p) || WhyNot(p[0]) == null))
                ?? programs.FirstOrDefault(p => WhyNot(p[0]) == null)
                ?? able[0]; // (it says why)
        }

        // Whether a startup project (with what it needs) can start: not a library.
        static bool IsProgram(List<Target> startup)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return startup.Count > 0 && !Builds(startup[0], "StaticLibrary") && !OnlyDll(startup[0]);
        }

        // Whether a program has the runtime, in itself or in a DLL it needs (an enabled static library alone brings none).
        static bool HasRuntime(List<Target> program)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return program.Any(t => IsOn(t) && !Builds(t, "StaticLibrary") || Get(t, "ThreadInsightLinkOnly") == "true");
        }

        // A project (its unique name), then the projects it depends on (C++ only; not projects that build no code: CMake's
        // ALL_BUILD, ZERO_CHECK, INSTALL).
        List<Target> WithDependencies(string first, out string? problem)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            problem = null;
            var result = new List<Target>();
            var solution = (IVsSolution)GetService(typeof(SVsSolution));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();
            queue.Enqueue(first);
            while (queue.Count > 0)
            {
                string name = queue.Dequeue();
                if (!seen.Add(name))
                    continue;
                if (solution.GetProjectOfUniqueName(name, out var hierarchy) != VSConstants.S_OK || hierarchy == null)
                    continue;
                hierarchy.GetProperty((uint)VSConstants.VSITEMID.Root, (int)__VSHPROPID.VSHPROPID_ExtObject, out object ext);
                if (!(ext is Project project))
                    continue;
                bool firstProject = seen.Count == 1;
                if (AsTarget(project, hierarchy) is Target target)
                {
                    if (!Builds(target, "Utility"))
                        result.Add(target);
                    else if (firstProject)
                    {
                        // CMake's default startup project: everything depends on it, all would be enabled.
                        problem = $"The startup project {project.Name} builds no program (a helper project, as CMake's ALL_BUILD).\n\n" +
                            "Right-click your program's project in Solution Explorer > Set as Startup Project, then try again.";
                        return result;
                    }
                }
                else if (firstProject)
                {
                    problem = $"The startup project {project.Name} is not a C++ project.";
                    return result;
                }
                foreach (var r in Required(name))
                    queue.Enqueue(r.UniqueName);
            }
            return result;
        }

        // The projects one depends on, directly.
        List<Project> Required(string project)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                if (_dte?.Solution.SolutionBuild.BuildDependencies.Item(project)?.RequiredProjects is object[] required)
                    return required.OfType<Project>().ToList();
            }
            catch (ArgumentException)
            {
            }
            return new List<Project>();
        }

        // A C++ project with its active configuration; null: another kind.
        static Target? AsTarget(Project project, IVsHierarchy hierarchy)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!string.Equals(project.Kind, CppProjectKind, StringComparison.OrdinalIgnoreCase) || !(hierarchy is IVsBuildPropertyStorage storage))
                return null;
            var config = project.ConfigurationManager?.ActiveConfiguration;
            return new Target
            {
                Project = project,
                Hierarchy = hierarchy,
                Storage = storage,
                Configuration = config == null ? "" : $"{config.ConfigurationName}|{config.PlatformName}",
            };
        }

        List<Target> AllCppProjects()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var solution = (IVsSolution)GetService(typeof(SVsSolution));
            var result = new List<Target>();
            void Visit(Project project)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (string.Equals(project.Kind, ProjectKinds.vsProjectKindSolutionFolder, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (ProjectItem item in project.ProjectItems)
                        if (item.SubProject != null)
                            Visit(item.SubProject);
                    return;
                }
                if (solution.GetProjectOfUniqueName(project.UniqueName, out var hierarchy) == VSConstants.S_OK && hierarchy != null && AsTarget(project, hierarchy) is Target target)
                    result.Add(target);
            }
            if (_dte?.Solution != null)
                foreach (Project project in _dte.Solution.Projects)
                    Visit(project);
            return result;
        }

        // Whether a project builds one of these kinds (Application, DynamicLibrary, StaticLibrary, Utility).
        static bool Builds(Target t, params string[] kinds)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return t.Storage.GetPropertyValue("ConfigurationType", t.Configuration, (uint)_PersistStorageType.PST_PROJECT_FILE, out string type) == VSConstants.S_OK &&
                kinds.Any(k => string.Equals(type, k, StringComparison.OrdinalIgnoreCase));
        }

        // Whether a project depends on one of these, directly or through others.
        bool DependsOn(string project, HashSet<string> these)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { project };
            var queue = new Queue<string>(seen);
            while (queue.Count > 0)
            {
                string name = queue.Dequeue();
                foreach (var r in Required(name))
                {
                    if (these.Contains(r.UniqueName))
                        return true;
                    if (seen.Add(r.UniqueName))
                        queue.Enqueue(r.UniqueName);
                }
            }
            return false;
        }

        // A property of the .vcxproj.user file, read from the file itself: Visual Studio loads C++ projects from a cache that
        // leaves out properties it does not know, so after a restart its own answer is empty until something in the project
        // changes.
        static string? Get(Target t, string name, bool thisConfigurationOnly = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                string file = t.Project.FullName + ".user";
                if (!File.Exists(file))
                    return null;
                string condition = $"'$(Configuration)|$(Platform)'=='{t.Configuration}'";
                return XDocument.Load(file).Root.Elements().Where(g => g.Name.LocalName == "PropertyGroup")
                    .Where(g => g.Attribute("Condition")?.Value.Replace(" ", "") is not string c ? !thisConfigurationOnly : string.Equals(c, condition.Replace(" ", ""), StringComparison.OrdinalIgnoreCase))
                    .Elements().LastOrDefault(e => e.Name.LocalName == name)?.Value;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is XmlException)
            {
                return null;
            }
        }

        static bool IsOn(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return string.Equals(Get(t, "ThreadInsightEnabled"), "true", StringComparison.OrdinalIgnoreCase);
        }

        // Whether the project imports another file where ThreadInsight.targets is to go.
        static bool ImportsOther(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return t.Storage.GetPropertyValue("ForceImportAfterCppTargets", t.Configuration, (uint)_PersistStorageType.PST_PROJECT_FILE, out string file) == VSConstants.S_OK &&
                !string.IsNullOrEmpty(file) && !file.EndsWith("ThreadInsight.targets", StringComparison.OrdinalIgnoreCase);
        }

        // The import that the .vcxproj.user file itself sets for this configuration, as it is written there (with its macros): in its
        // place, or where SetImport keeps it. Null: none.
        static string? OwnImport(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string? file = Get(t, "ForceImportAfterCppTargets", thisConfigurationOnly: true);
            if (string.IsNullOrEmpty(file) || file!.EndsWith("ThreadInsight.targets", StringComparison.OrdinalIgnoreCase))
                file = Get(t, ThenImport, thisConfigurationOnly: true);
            return string.IsNullOrEmpty(file) || file == ProjectsImport ? null : file;
        }

        // ThreadInsight.targets into the project's build. One that has an import of its own there keeps it: the .vcxproj.user file is
        // read after the project, so the first property gets the project's file, which ThreadInsight.targets then imports. An import
        // in the .vcxproj.user file itself would be overwritten: the first property keeps it, and Clear puts it back.
        // False: the project's build sets it again later (Directory.Build.targets), it can't be enabled.
        static bool SetImport(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (OwnImport(t) is string own)
                t.Storage.SetPropertyValue(ThenImport, t.Configuration, UserFile, own);
            else if (ImportsOther(t))
                t.Storage.SetPropertyValue(ThenImport, t.Configuration, UserFile, ProjectsImport);
            t.Storage.SetPropertyValue("ForceImportAfterCppTargets", t.Configuration, UserFile, TargetsInUserFile);
            return !ImportsOther(t);
        }

        // A configuration the hooks may go into: UseDebugLibraries true (VS projects), or with Debug in its name (Debug,
        // RelWithDebInfo; CMake sets no UseDebugLibraries). Not one that may ship (Release).
        static bool DebugBuild(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return t.Configuration.IndexOf("Debug", StringComparison.OrdinalIgnoreCase) >= 0 || t.Configuration.IndexOf("DebInfo", StringComparison.OrdinalIgnoreCase) >= 0 ||
                t.Storage.GetPropertyValue("UseDebugLibraries", t.Configuration, (uint)_PersistStorageType.PST_PROJECT_FILE, out string debug) == VSConstants.S_OK &&
                string.Equals(debug, "true", StringComparison.OrdinalIgnoreCase);
        }

        // Why a project can't have it; null: it can.
        static string? WhyNot(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!t.Configuration.EndsWith("|x64", StringComparison.OrdinalIgnoreCase))
                return $"Thread::Insight works for x64 programs only; the active configuration of {t.Project.Name} is {t.Configuration}.";
            if (!DebugBuild(t))
                return $"{t.Project.Name} in {t.Configuration} is not a debug build (a Release build). Thread::Insight goes into Debug builds only, so that no program ships with it by accident.\n\n" +
                    "Switch to your Debug configuration, then try again.";
            return !IsOn(t) && Locked(t) ? LockedFile(t) : null; // (on already: nothing to write)
        }

        // The same in a few words, for a list of projects.
        static string ShortWhyNot(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return !t.Configuration.EndsWith("|x64", StringComparison.OrdinalIgnoreCase) ? $"{t.Configuration}, not x64"
                : !DebugBuild(t) ? $"{t.Configuration} is not a debug build"
                : "its .vcxproj.user file is read-only";
        }

        // Its .user file can't be written (checked in to version control): the switch would be on in this Visual Studio and off in
        // the file, which is what everything else here goes by.
        static bool Locked(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var file = new FileInfo(t.Project.FullName + ".user");
            return file.Exists && file.IsReadOnly;
        }

        static string LockedFile(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return $"{Path.GetFileName(t.Project.FullName)}.user is read-only, and Thread::Insight is switched on and off there.\n\nMake the file writable, then try again:\n{t.Project.FullName}.user";
        }

        const uint UserFile = (uint)_PersistStorageType.PST_USER_FILE;
        const string ThenImport = "ThreadInsightThenImport"; // the project's own import, see SetImport
        const string ProjectsImport = "$(ForceImportAfterCppTargets)";
        const string ByHand = "ThreadInsightByHand"; // enabled by the user for just these projects: Start adds no others

        string? _skippedSaid; // by the last bar about skipped projects

        // Enabled for these projects (those that can have it): written to their .vcxproj.user files. The projects changed;
        // null: the first one can't have it, or the runtime is not installed (it said why). choice: only these, Start adds no others.
        List<Target>? Enable(List<Target> targets, bool byHand, bool choice = true)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (targets.Count == 0)
                return null;
            CloseHint(); // out of date
            var able = targets.Where(t => WhyNot(t) == null).ToList();
            if (WhyNot(targets[0]) is string problem && (!byHand || able.Count == 0))
            {
                Show(problem, OLEMSGICON.OLEMSGICON_WARNING);
                return null;
            }
            var skipped = targets.Except(able).ToList();
            foreach (var t in skipped)
                Log($"Thread::Insight: not enabled for {t.Project.Name}, its calls are not shown: {WhyNot(t)!.Split('\n')[0]}");
            if (!RuntimeReady())
                return null;
            var changed = able.Where(t => !IsOn(t)).ToList();
            // Asked for by the user, or by Start with something to enable or others skipped than last time (not at each start).
            string said = string.Join("|", skipped.Select(t => t.Project.UniqueName + ShortWhyNot(t)));
            if (skipped.Count > 0 && (byHand || changed.Count > 0 || said != _skippedSaid))
                Hint($"Thread::Insight can't be enabled for {Names(skipped, t => $"{t.Project.Name} ({ShortWhyNot(t)})")}. {(skipped.Count == 1 ? "Its" : "Their")} calls are not shown.");
            _skippedSaid = said;
            var overridden = new List<Target>();
            using (var progress = new Progress(this, "Enabling Thread::Insight", changed.Count))
            {
                foreach (var t in changed)
                {
                    progress.Next(t.Project.Name);
                    t.Storage.SetPropertyValue("ThreadInsightEnabled", t.Configuration, UserFile, "true");
                    Remove(t, "ThreadInsightLinkOnly");
                    if (!SetImport(t))
                    {
                        Clear(t);
                        overridden.Add(t);
                        Log($"Thread::Insight: not enabled for {t.Project.Name}: its build files set ForceImportAfterCppTargets after {t.Project.FullName}.user is read.");
                        if (!byHand && overridden.Contains(targets[0])) // (the first one) nothing will start: the others stay as they are
                            break;
                        continue;
                    }
                    Save(t);
                    if (!IsOn(t)) // the file was changed outside (version control): on already for Visual Studio, nothing was written
                    {
                        t.Storage.SetPropertyValue("ThreadInsightEnabled", t.Configuration, UserFile, "false");
                        t.Storage.SetPropertyValue("ThreadInsightEnabled", t.Configuration, UserFile, "true");
                        Save(t);
                    }
                    Log($"Thread::Insight: enabled for {t.Project.Name} ({t.Configuration})");
                }
            }
            if (overridden.Count > 0)
            {
                changed = changed.Except(overridden).ToList();
                string text = $"Thread::Insight can't be enabled for {Names(overridden, t => t.Project.Name)}: the project's own build files override its setting.";
                if (!byHand && overridden.Contains(targets[0]))
                {
                    CloseHint();
                    Forget();
                    Show(text, OLEMSGICON.OLEMSGICON_WARNING);
                    return null;
                }
                Hint(text + $" {(overridden.Count == 1 ? "Its" : "Their")} calls are not shown.");
            }
            Settle(byHand && choice);
            return changed;
        }

        // Out of these projects. The projects changed.
        List<Target> Disable(List<Target> targets)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            CloseHint();
            var changed = targets.Where(IsOn).ToList();
            var locked = changed.Where(Locked).ToList();
            changed = changed.Except(locked).ToList();
            using (var progress = new Progress(this, "Disabling Thread::Insight", changed.Count))
            {
                foreach (var t in changed)
                {
                    progress.Next(t.Project.Name);
                    Clear(t);
                    Log($"Thread::Insight: disabled for {t.Project.Name} ({t.Configuration})");
                }
                Settle(byHand: true); // what is left is the user's choice
            }
            foreach (var t in locked)
                Log($"Thread::Insight: still enabled for {t.Project.Name}: {LockedFile(t).Split('\n')[0]}");
            if (locked.Count > 0)
                Show(LockedFile(locked[0]), OLEMSGICON.OLEMSGICON_WARNING);
            return changed;
        }

        void Clear(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string? own = OwnImport(t);
            Remove(t, "ThreadInsightEnabled", "ThreadInsightLinkOnly", ByHand, "ForceImportAfterCppTargets", ThenImport);
            if (own != null)
                t.Storage.SetPropertyValue("ForceImportAfterCppTargets", t.Configuration, UserFile, own);
            Save(t);
        }

        // One written first: that loads the project from its file; one still from the cache (see Get) has nothing to remove. Only
        // one: Visual Studio evaluates the whole project after each write (20 ms or more; 300 projects took 50 s).
        static void Remove(Target t, params string[] names)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var there = names.Where(n => Get(t, n) != null).ToList();
            if (there.Count == 0)
                return;
            t.Storage.SetPropertyValue(there[0], t.Configuration, UserFile, "false");
            foreach (string name in there)
                t.Storage.RemoveProperty(name, t.Configuration, UserFile);
        }

        // The .user file written now (also for builds outside Visual Studio).
        void Save(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            int saved = ((IVsSolution)GetService(typeof(SVsSolution))).SaveSolutionElement((uint)__VSSLNSAVEOPTIONS.SLNSAVEOPT_SaveIfDirty, t.Hierarchy, 0);
            if (saved != VSConstants.S_OK)
                Log($"Thread::Insight: {t.Project.FullName}.user could not be saved (0x{saved:X8}).");
        }

        // Visual Studio's window for what takes long (it stands still meanwhile): after a second, the project it is at.
        sealed class Progress : IDisposable
        {
            readonly IVsThreadedWaitDialog2? _dialog;
            readonly string _what;
            readonly int _of;
            int _at;

            public Progress(ThreadInsightPackage package, string what, int of)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                (_what, _of) = (what, of);
                if (of > 1 && package.GetService(typeof(SVsThreadedWaitDialogFactory)) is IVsThreadedWaitDialogFactory factory &&
                    factory.CreateInstance(out _dialog) == VSConstants.S_OK)
                    _dialog?.StartWaitDialogWithPercentageProgress("Thread::Insight", what + "…", "", null, what + "…", false, 1, of, 0);
            }

            public void Next(string project)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                _at++;
                _dialog?.UpdateProgress($"{_what}: {_at} of {_of} projects", project, $"{_what}: {project}", _at, _of, true, out _);
            }

            public void Dispose()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                _dialog?.EndWaitDialog(out _);
            }
        }

        // After a change: who chose the enabled projects, and the runtime alone for the other programs that use one of them
        // (unit tests linking an enabled static library), so that they link (_penter/_pexit).
        void Settle(bool byHand)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var all = AllCppProjects();
            var on = new HashSet<string>(all.Where(IsOn).Select(t => t.Project.UniqueName), StringComparer.OrdinalIgnoreCase);
            foreach (var t in all)
            {
                if (Locked(t))
                {
                    if (on.Count > 0 && !on.Contains(t.Project.UniqueName) && Builds(t, "Application", "DynamicLibrary") && DependsOn(t.Project.UniqueName, on))
                        Log($"Thread::Insight: {t.Project.Name} uses an enabled project, but can't be set up for it: {LockedFile(t).Split('\n')[0]}");
                    continue;
                }
                if (on.Contains(t.Project.UniqueName))
                {
                    if (byHand == (Get(t, ByHand) == "true"))
                        continue;
                    if (byHand)
                        t.Storage.SetPropertyValue(ByHand, t.Configuration, UserFile, "true");
                    else
                        Remove(t, ByHand);
                    Save(t);
                    continue;
                }
                bool linkOnly = Get(t, "ThreadInsightLinkOnly") == "true";
                // Not a Release or 32-bit project: ThreadInsight.targets refuses to build it with the runtime. It links without
                // it too (the empty hooks in an enabled static library, ThreadInsightNoHooks.lib).
                bool needs = on.Count > 0 && Builds(t, "Application", "DynamicLibrary") && WhyNot(t) == null && DependsOn(t.Project.UniqueName, on);
                if (needs && !linkOnly)
                {
                    t.Storage.SetPropertyValue("ThreadInsightLinkOnly", t.Configuration, UserFile, "true");
                    if (!SetImport(t))
                    {
                        Clear(t);
                        continue;
                    }
                    Save(t);
                    Log($"Thread::Insight: runtime only for {t.Project.Name} ({t.Configuration}): it uses an enabled project");
                }
                else if (!needs && linkOnly)
                    Clear(t);
            }
            Forget();
        }

        // Whether any project has it now (the toolbar asks often: a large solution is not walked each time).
        bool? _anyOn;
        bool AnyOn
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return _anyOn ??= AllCppProjects().Any(IsOn);
            }
        }

        // Another configuration or other projects: what the bars say may be over.
        void Changed()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            CloseHint();
            _skippedSaid = null;
            _severalSaid = null;
            Forget();
        }

        void Forget()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _anyOn = null;
            _selected.At = default;
            ProjectMarks.Refresh();
        }

        static bool IsOn(IVsHierarchy hierarchy)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            hierarchy.GetProperty((uint)VSConstants.VSITEMID.Root, (int)__VSHPROPID.VSHPROPID_ExtObject, out object ext);
            return ext is Project project && AsTarget(project, hierarchy) is Target target && IsOn(target);
        }

        // No build and no debugging: projects can be switched.
        bool Idle
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return _afterBuild == null && _dte?.Debugger?.CurrentMode == dbgDebugMode.dbgDesignMode &&
                    _dte.Solution.SolutionBuild.BuildState != vsBuildState.vsBuildStateInProgress;
            }
        }

        // The button's menu: enabled for the startup project and what it needs, or disabled in the whole solution.
        void Turn()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (AllCppProjects().Any(IsOn))
            {
                Clean(Disable(AllCppProjects()));
                return;
            }
            var targets = Targets(out string? problem);
            if (problem != null)
                Show(problem, OLEMSGICON.OLEMSGICON_WARNING);
            else
                Clean(Enable(targets, byHand: false));
        }

        // The right-click menus of a project and of the solution: only what would change something.
        void AddContextCommands(OleMenuCommandService commands)
        {
            void Add(int id, Func<List<Target>> which, bool enable, Action<OleMenuCommand>? look = null, bool choice = true)
            {
                var command = new OleMenuCommand((s, e) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    Clean(enable ? Enable(which(), byHand: true, choice) : Disable(which()));
                }, new CommandID(CommandSet, id));
                command.BeforeQueryStatus += (s, e) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    var targets = which();
                    command.Visible = targets.Any(t => IsOn(t) != enable);
                    command.Enabled = Idle;
                    look?.Invoke(command);
                };
                commands.AddCommand(command);
            }
            Add(CmdProjectOnAll, () => Selected(true), true, c => c.Visible &= Selected(true).Count > Selected(false).Count);
            Add(CmdProjectOn, () => Selected(false), true);
            Add(CmdProjectOffAll, () => Selected(true), false, c => c.Visible &= Selected(true).Count > Selected(false).Count);
            Add(CmdProjectOff, () => Selected(false), false);
            // All of them, not a choice of some: Start adds a project that was not loaded now.
            Add(CmdSolutionOn, () => AllCppProjects().Where(t => !Builds(t, "Utility")).ToList(), true, choice: false);
            Add(CmdSolutionOff, AllCppProjects, false);
        }

        // The projects right-clicked, with what they depend on. Each entry of the menu asks: looked up once for all of them.
        (string Names, DateTime At, List<Target> Alone, List<Target> All) _selected = ("", default, new List<Target>(), new List<Target>());

        List<Target> Selected(bool dependencies)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var alone = new List<Target>();
            var all = new List<Target>();
            try
            {
                var projects = ((_dte?.ActiveSolutionProjects as object[]) ?? Array.Empty<object>()).OfType<Project>().ToList();
                string names = string.Join("|", projects.Select(p => p.UniqueName));
                if (names != _selected.Names || (DateTime.UtcNow - _selected.At).TotalSeconds > 1)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var project in projects)
                    {
                        var found = WithDependencies(project.UniqueName, out string? problem);
                        if (problem != null)
                            continue;
                        alone.AddRange(found.Take(1));
                        all.AddRange(found.Where(t => seen.Add(t.Project.UniqueName)));
                    }
                    _selected = (names, DateTime.UtcNow, alone, all);
                }
                return dependencies ? _selected.All : _selected.Alone;
            }
            catch (COMException) // the solution is loading
            {
                return alone;
            }
        }

        // What was built for these projects removed: the next build makes it anew (Visual Studio's up-to-date check does not
        // see the switch).
        void Clean(List<Target>? changed)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (changed == null || changed.Count == 0)
                return;
            var builder = (IVsSolutionBuildManager2)GetService(typeof(SVsSolutionBuildManager));
            uint clean = (uint)VSSOLNBUILDUPDATEFLAGS.SBF_OPERATION_CLEAN;
            bool started = builder.StartUpdateSpecificProjectConfigurations((uint)changed.Count, changed.Select(t => t.Hierarchy).ToArray(), null,
                changed.Select(t => 0u).ToArray(), changed.Select(t => 0u).ToArray(), null, clean, 0) == VSConstants.S_OK;
            string names = string.Join(", ", changed.Select(t => t.Project.Name));
            Log(started ? $"Thread::Insight: the next build compiles {names} again." : $"Thread::Insight: a build is running: rebuild {names} yourself.");
        }

        // A build of projects and those they depend on; clean first: a rebuild (Visual Studio's up-to-date check does not see the
        // switch). False: it could not start (a build is running).
        bool Build(List<Target> targets, bool clean)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var builder = (IVsSolutionBuildManager2)GetService(typeof(SVsSolutionBuildManager));
            uint flags = (uint)VSSOLNBUILDUPDATEFLAGS.SBF_OPERATION_BUILD | (clean ? (uint)VSSOLNBUILDUPDATEFLAGS.SBF_OPERATION_CLEAN : 0);
            return (targets.Count == 1 ? builder.StartSimpleUpdateProjectConfiguration(targets[0].Hierarchy, null, null, flags, 0, 0)
                : builder.StartUpdateProjectConfigurations((uint)targets.Count, targets.Select(t => t.Hierarchy).ToArray(), flags, 0)) == VSConstants.S_OK;
        }

        // Start with ThreadInsight: enabled if it is not, the startup project and what it needs built (only those; rebuilt
        // when it was just enabled), the viewer opened or brought to the front, the program started (F5; debug false: Ctrl+F5).
        void Run(bool debug)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!ViewerRunning && !DotNetRuntime.Installed)
            {
                AskForDotNet(); // before anything is built or started: there would be no viewer
                return;
            }
            // Being debugged now: the viewer only (attached to it); F5 would only continue it.
            if (_dte?.Debugger != null && _dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode)
            {
                ShowViewer();
                return;
            }
            const string Busy = "A build is running: Start with Thread::Insight again when it is done.";
            if (_dte?.Solution?.SolutionBuild?.BuildState == vsBuildState.vsBuildStateInProgress)
            {
                Show(Busy, OLEMSGICON.OLEMSGICON_WARNING); // before anything is enabled
                return;
            }
            var targets = Targets(out string? problem);
            if (problem != null || targets.Count == 0)
            {
                Show(problem ?? "No C++ project to run.", OLEMSGICON.OLEMSGICON_WARNING);
                return;
            }
            if (!RuntimeReady())
                return;
            // The user enabled just these projects (right-click): no others are added. Only when this start can show something of
            // them: one the startup project needs, or a DLL, which it may load.
            var build = new List<Target> { targets[0] };
            var on = AllCppProjects().Where(IsOn).ToList();
            bool byHand = on.Any(t => Get(t, ByHand) == "true") && (targets.Any(IsOn) || on.Any(t => Builds(t, "DynamicLibrary")));
            bool switched = false;
            if (byHand)
            {
                // A program not loaded when the projects were chosen, or that needs one of them since: the runtime too, and rebuilt
                // (Visual Studio's up-to-date check does not see it: the program had no runtime, and the viewer went on waiting).
                bool LinkOnly(Target t)
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    return Get(t, "ThreadInsightLinkOnly") == "true";
                }
                var notYet = targets.Where(t => !LinkOnly(t)).ToList();
                Settle(byHand: true);
                switched = notYet.Any(LinkOnly);
                build.AddRange(on.Where(t => Builds(t, "DynamicLibrary") && !targets.Any(n => n.Project.UniqueName == t.Project.UniqueName)));
                Log("Thread::Insight: shows the projects you enabled: " + string.Join(", ", on.Select(t => t.Project.Name)) + ".");
                // Without the runtime in the program (or a DLL it needs), an enabled static library in it links to empty hooks: no
                // calls, without a word.
                CloseHint();
                var libraries = new HashSet<string>(targets.Where(t => IsOn(t) && Builds(t, "StaticLibrary")).Select(t => t.Project.UniqueName), StringComparer.OrdinalIgnoreCase);
                var without = targets.Where(t => !IsOn(t) && Builds(t, "Application", "DynamicLibrary") && Get(t, "ThreadInsightLinkOnly") != "true" &&
                    WhyNot(t) != null && DependsOn(t.Project.UniqueName, libraries)).ToList();
                if (without.Count > 0)
                    Hint($"Thread::Insight can't be set up for {Names(without, t => $"{t.Project.Name} ({ShortWhyNot(t)})")}. The calls of the enabled static libraries in {(without.Count == 1 ? "it" : "them")} are not shown.");
            }
            else
            {
                // Else the startup project and all it needs: also a dependency added since.
                var changed = Enable(targets, byHand: false);
                if (changed == null)
                    return;
                switched = changed.Count > 0;
                if (switched)
                    HintLeftOut(targets);
            }
            HintSeveral(targets[0]);
            // Due until it succeeded: at the next start nothing is switched any more, and Visual Studio may take what was not
            // rebuilt for up to date.
            string rebuild = targets[0].Project.FullName + "|" + targets[0].Configuration;
            if (switched)
                _rebuildDue.Add(rebuild);
            switched = _rebuildDue.Contains(rebuild);
            _afterBuild = ok =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!ok)
                {
                    Log("Thread::Insight: the build failed or was canceled: the program is not started.");
                    return;
                }
                _rebuildDue.Remove(rebuild);
                if (OnlyDll(targets[0]))
                {
                    ShowViewer(alone: true);
                    if (!ViewerRunning) // it could not start: said
                        return;
                    Show($"{targets[0].Project.Name} is built with Thread::Insight. It is a DLL: click Start… in the viewer and select the program that loads it.\n\n" +
                        "To start it from here each time, enter that program in the project's properties, Debugging > Command.", OLEMSGICON.OLEMSGICON_INFO);
                    return;
                }
                bool started = ShowViewer();
                if (!ViewerRunning) // it could not start: said
                    return;
                var next = started ? null : TellViewer();
                _ = JoinableTaskFactory.RunAsync(async () =>
                {
                    // A viewer just started: the program only once it waits (else it took the program for one that was
                    // there before it, and did not attach).
                    if (started && !await ViewerWaitsAsync())
                        Log("Thread::Insight: the viewer did not get ready in time: the program starts all the same (it may not attach).");
                    if (next != null && !await ViewerTakesNextAsync(next))
                        Log("Thread::Insight: the open viewer did not answer in time: the program starts all the same (it may not attach).");
                    await JoinableTaskFactory.SwitchToMainThreadAsync();
                    try
                    {
                        _dte?.ExecuteCommand(debug ? "Debug.Start" : "Debug.StartWithoutDebugging");
                    }
                    catch (COMException e)
                    {
                        Log("Thread::Insight: could not start the program: " + e.Message);
                    }
                });
            };
            if (!Build(build, clean: switched))
            {
                _afterBuild = null;
                Show(Busy, OLEMSGICON.OLEMSGICON_WARNING);
                return;
            }
            Log(switched ? $"Thread::Insight: enabled; rebuilding {targets[0].Project.Name} and the projects it depends on, then it starts."
                : $"Thread::Insight: building {targets[0].Project.Name} and the projects it depends on (if needed), then it starts.");
        }

        readonly HashSet<string> _rebuildDue = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // startup projects, see Run

        // The solution's DLLs the startup project does not depend on: it may load them while it runs (LoadLibrary), and their
        // calls would be missing without a word. A bar below the toolbars, once each time Start enables projects by itself.
        void HintLeftOut(List<Target> targets)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var names = AllCppProjects().Where(t => !IsOn(t) && Builds(t, "DynamicLibrary") && WhyNot(t) == null).Select(t => t.Project.Name).ToList();
            if (names.Count == 0)
                return;
            Hint($"Thread::Insight is not enabled for {(names.Count == 1 ? "the DLL" : "these DLLs")}: {Names(names, n => n)}. {targets[0].Project.Name} does not depend on " +
                $"{(names.Count == 1 ? "it" : "them")}. If it loads {(names.Count == 1 ? "it" : "one")} while it runs, right-click the DLL's project and choose Enable Thread::Insight.");
        }

        // Visual Studio starts all startup projects, the viewer shows one program: which one, and that the others are not shown.
        // Once, until something changes.
        void HintSeveral(Target first)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var all = StartupProjects();
            if (all.Count < 2 || OnlyDll(first))
                return;
            // Those with the runtime: the viewer takes the program that comes first. None: a DLL has it, which one of them may load.
            var shown = all.Select(n => WithDependencies(n, out _)).Where(p => IsProgram(p) && HasRuntime(p)).Select(p => p[0].Project.Name).ToList();
            if (shown.Count == 0 && !AllCppProjects().Any(t => IsOn(t) && Builds(t, "DynamicLibrary")))
                return; // nothing is shown: said by another bar
            string said = string.Join("|", all) + ":" + string.Join("|", shown);
            if (said == _severalSaid)
                return;
            _severalSaid = said;
            Hint($"This solution starts {all.Count} projects, and the viewer shows one program at a time. " +
                (shown.Count == 0 ? "It shows the first one that loads a DLL with Thread::Insight."
                    : shown.Count == 1 ? $"It shows {shown[0]}."
                    : $"It shows the first one that starts: {(shown.Count > 3 ? Names(shown, n => n) : string.Join(", ", shown.Take(shown.Count - 1)) + " or " + shown.Last())}.") +
                " To choose another one, set it as the only startup project.");
        }

        string? _severalSaid;

        static string Names<T>(List<T> all, Func<T, string> name) => string.Join(", ", all.Take(3).Select(name)) + (all.Count > 3 ? $" and {all.Count - 3} more" : "");

        // A bar below the toolbars, until it is closed or out of date.
        void Hint(string text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Log(text);
            if (GetService(typeof(SVsShell)) is IVsShell shell && shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out object host) == VSConstants.S_OK &&
                host is IVsInfoBarHost bars && GetService(typeof(SVsInfoBarUIFactory)) is IVsInfoBarUIFactory factory)
            {
                var bar = factory.CreateInfoBar(new InfoBarModel(text, KnownMonikers.StatusInformation, isCloseButtonVisible: true));
                bars.AddInfoBar(bar);
                _hints.Add(bar);
            }
        }

        readonly List<IVsInfoBarUIElement> _hints = new List<IVsInfoBarUIElement>();

        void CloseHint()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            foreach (var bar in _hints)
                bar.Close(); // closed by the user already: nothing happens
            _hints.Clear();
        }

        // A DLL without a program to start for it (Debugging > Command, by default the DLL itself).
        static bool OnlyDll(Target t)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string? Property(string name) =>
                t.Storage.GetPropertyValue(name, t.Configuration, (uint)_PersistStorageType.PST_PROJECT_FILE, out string value) == VSConstants.S_OK ? value : null;
            if (!Builds(t, "DynamicLibrary"))
                return false;
            string command = (Property("LocalDebuggerCommand") ?? "").Trim().Trim('"');
            return command.Length == 0 || string.Equals(command, Property("TargetPath"), StringComparison.OrdinalIgnoreCase);
        }

        // ---- Viewer

        bool ViewerRunning
        {
            get
            {
                try
                {
                    return _viewer != null && !_viewer.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
        }

        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);

        // The viewer's sign that it waits for the next program (SharedBlock.WaitingViewerEvent, lv::kWaitingViewerEvent):
        // made once it has listed the programs there before it.
        const string WaitingViewerEvent = @"Local\ThreadInsight_WaitingViewer";

        // A viewer open already is told that a program starts now (SharedBlock.NextProgramEvent): it waits for it, also when it
        // shows another program, was detached, or its program has ended. Null: no viewer to tell.
        EventWaitHandle? TellViewer()
        {
            try
            {
                if (_viewer == null || _viewer.HasExited ||
                    !EventWaitHandle.TryOpenExisting($@"Local\ThreadInsight_Viewer_{_viewer.Id}_Next", out var next))
                    return null;
                next.Set();
                return next;
            }
            catch (Exception e) when (e is InvalidOperationException || e is UnauthorizedAccessException)
            {
                return null;
            }
        }

        // Until the viewer told waits for the program: it resets the event then (at most 15 s).
        async System.Threading.Tasks.Task<bool> ViewerTakesNextAsync(EventWaitHandle next)
        {
            using (next)
            {
                var viewer = _viewer;
                for (var waited = Stopwatch.StartNew(); waited.ElapsedMilliseconds < 15_000; )
                {
                    if (!next.WaitOne(0))
                        return true;
                    if (viewer == null || viewer.HasExited)
                        return false;
                    await Task.Delay(20);
                }
                return false;
            }
        }

        // Until the viewer started waits for the program (at most 15 s; false: not in time, or it ended).
        async System.Threading.Tasks.Task<bool> ViewerWaitsAsync()
        {
            var viewer = _viewer;
            for (var waited = Stopwatch.StartNew(); waited.ElapsedMilliseconds < 15_000; )
            {
                try
                {
                    if (EventWaitHandle.TryOpenExisting(WaitingViewerEvent, out var waiting))
                    {
                        waiting.Dispose();
                        return true;
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    // A viewer that runs as administrator waits too: the one started is asked itself. (The program was never
                    // started, without a word.)
                    if (TellViewer() is EventWaitHandle next)
                        return await ViewerTakesNextAsync(next);
                }
                if (viewer == null || viewer.HasExited)
                    return false;
                await Task.Delay(50);
            }
            return false;
        }

        // The viewer alone: it waits for nothing until it is told to (its Start program, Auto attach, or Start with
        // Thread::Insight here); attached to the program being debugged, if there is one.
        void OpenViewer()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!ViewerRunning && !DotNetRuntime.Installed)
                AskForDotNet();
            else
                ShowViewer(alone: true);
        }

        // The viewer opened (waiting for the program, or attached to the one being debugged); open already: to the front.
        // True: started now.
        bool ShowViewer(bool alone = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (ViewerRunning)
            {
                _viewer!.Refresh();
                var window = _viewer.MainWindowHandle;
                if (window != IntPtr.Zero)
                {
                    if (IsIconic(window))
                        ShowWindow(window, 9); // SW_RESTORE
                    SetForegroundWindow(window);
                }
                return false;
            }
            string exe = Path.Combine(ExtensionFolder, "viewer", "ThreadInsight.exe");
            if (!File.Exists(exe))
            {
                Show($"The viewer is missing: {exe}", OLEMSGICON.OLEMSGICON_CRITICAL);
                return false;
            }
            // A program being debugged now: attached to it; else waiting for the next one started.
            int pid = 0;
            try
            {
                if (_dte?.Debugger?.DebuggedProcesses != null)
                    foreach (EnvDTE.Process p in _dte.Debugger.DebuggedProcesses)
                    {
                        pid = p.ProcessID;
                        break;
                    }
            }
            catch (COMException)
            {
            }
            // Visual Studio's theme: a dark tool window background, a dark viewer.
            var background = VSColorTheme.GetThemedColor(EnvironmentColors.ToolWindowBackgroundColorKey);
            bool dark = background.R * 0.299 + background.G * 0.587 + background.B * 0.114 < 128;
            string arguments = (pid != 0 ? $"--pid {pid} --follow " : alone ? "" : "--wait --follow ") + "--theme " + (dark ? "dark" : "light");
            try
            {
                _viewer = System.Diagnostics.Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) });
            }
            catch (System.ComponentModel.Win32Exception e) // blocked by Windows or a virus scanner
            {
                Log($"Thread::Insight: {exe} could not be started: {e.Message}");
                Show($"The viewer could not be started: {e.Message}\n\n{exe}", OLEMSGICON.OLEMSGICON_CRITICAL);
                return false;
            }
            Log(pid != 0 ? $"Thread::Insight: viewer attached to process {pid}; it follows the program's next starts too."
                : alone ? "Thread::Insight: viewer opened."
                : "Thread::Insight: viewer waits for the program (F5 or Ctrl+F5); it follows each start.");
            return true;
        }

        void CloseViewer()
        {
            var viewer = _viewer;
            _viewer = null;
            try
            {
                if (viewer == null || viewer.HasExited)
                    return;
                viewer.CloseMainWindow();
                if (!viewer.WaitForExit(3000))
                    viewer.Kill();
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
        }
    }
}
