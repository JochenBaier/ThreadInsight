// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using ThreadInsight.Core;

namespace ThreadInsight.Diagram
{
    /// <summary>
    /// Opens a function where it is in the source, in Visual Studio: in a running instance through its
    /// automation object (DTE, from the running object table: no plugin needed), the one whose
    /// solution has the file, else the first; at the function's first line, its window in front.
    /// No Visual Studio running: started with the file (devenv /edit, the newest installed, found with
    /// vswhere). No Visual Studio at all: a source file with the program Windows opens it with (no line).
    /// </summary>
    public static class SourceOpener
    {
        /// <summary>For tests: says what it would start, starts nothing.</summary>
        public static bool DryRun { get; set; }
        static readonly HashSet<string> s_sourceFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".c", ".cc", ".cpp", ".cxx", ".c++", ".cppm", ".ixx", ".h", ".hh", ".hpp", ".hxx", ".h++", ".inl", ".inc", ".ipp", ".tpp", ".txx", ".tcc",
        };
        static string? s_devenv;
        static bool s_looked;

        /// <summary>
        /// The function whose source a call opens, for the workspace's rows, the I/O panel and the static initialization window
        /// alike (each found it differently: one had a source where another had none). An application function with a source:
        /// itself. A Windows call or a library function: the nearest application function above it (WaitForSingleObject under
        /// std::thread::join: the function that calls join), one whose file is on this PC and has a line first; none: the
        /// nearest function with any source. Null: none known.
        /// </summary>
        /// <param name="callers">Its callers, the direct one first.</param>
        public static CallTreeNode? For(CallTreeNode node, IEnumerable<CallTreeNode> callers)
        {
            static bool Has(CallTreeNode n) => n.Os == OsKind.None && !string.IsNullOrEmpty(n.SourceFile);
            if (Has(node) && !node.IsLibrary)
                return node;
            CallTreeNode? own = null, any = Has(node) ? node : null;
            foreach (var up in callers)
            {
                if (!Has(up))
                    continue;
                if (!up.IsLibrary && up.SourceLine > 0 && OnThisPc(up.SourceFile!))
                    return up;
                own ??= up.IsLibrary ? null : up;
                any ??= up;
            }
            return own ?? any;
        }

        // Asked for the same few files again and again (the selected row, at every update).
        static bool OnThisPc(string file) => s_onThisPc.GetOrAdd(file, File.Exists);
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> s_onThisPc = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Opens n's source; returns what happened, for a status line.</summary>
        public static string Open(CallTreeNode n)
        {
            if (n.Os != OsKind.None)
                return $"{n.Function} is an OS call: no source.";
            if (string.IsNullOrEmpty(n.SourceFile))
                return $"{n.Function}: no source line in its PDB (library or runtime code).";
            if (!File.Exists(n.SourceFile))
                return $"{n.Function}: {n.SourceFile} is not on this PC (built elsewhere).";
            string file = n.SourceFile!;
            try
            {
                if (!DryRun && OpenInRunning(file, n.SourceLine) is string opened)
                    return $"Opened in {opened}: {Path.GetFileName(file)}({n.SourceLine}), {n.Function}";
                string? devenv = Devenv();
                if (devenv != null)
                {
                    // A path has no quotes in it (Windows does not allow them): quoted as it is.
                    string arguments = $"/edit \"{file}\"" + (n.SourceLine > 0 ? $" /command \"Edit.GoTo {n.SourceLine}\"" : "");
                    if (DryRun)
                        return $"{devenv} {arguments}";
                    Process.Start(new ProcessStartInfo(devenv, arguments) { UseShellExecute = false });
                    return $"Visual Studio started: {Path.GetFileName(file)}({n.SourceLine}), {n.Function}";
                }
                // With its own program, a source file only: the path is the .pdb's, and Windows would run a script or a program.
                if (!s_sourceFiles.Contains(Path.GetExtension(file)))
                    return $"Visual Studio not found, and {Path.GetFileName(file)} is not a known kind of source file: not opened ({file}).";
                if (DryRun)
                    return file;
                Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
                return $"Visual Studio not found: opened {Path.GetFileName(file)} (line {n.SourceLine}).";
            }
            catch (BusyException)
            {
                return $"Visual Studio is busy (a dialog open in it?): {Path.GetFileName(file)}({n.SourceLine}) not opened. Try again.";
            }
            catch (Exception e) // any: on a thread of its own it would end the viewer
            {
                return $"Could not open {file}: {e.Message}";
            }
        }

        // Visual Studio instances running: their DTE objects (display names "!VisualStudio.DTE.18.0:4711").
        static List<object> RunningDtes()
        {
            var result = new List<object>();
            if (GetRunningObjectTable(0, out var table) != 0 || table == null)
                return result;
            table.EnumRunning(out var monikers);
            if (monikers == null || CreateBindCtx(0, out var context) != 0)
                return result;
            var one = new IMoniker[1];
            while (monikers.Next(1, one, IntPtr.Zero) == 0)
            {
                try
                {
                    one[0].GetDisplayName(context, null, out string name);
                    if (name != null && name.StartsWith("!VisualStudio.DTE.", StringComparison.Ordinal) && table.GetObject(one[0], out object dte) == 0 && dte != null)
                        result.Add(dte);
                }
                catch (COMException)
                {
                }
            }
            return result;
        }

        // Opens the file in a running instance at the line; its name ("Visual Studio 18.0"), or null: none runs (or it just ended).
        // Visual Studio rejects calls while it is busy, often for a moment right after it opened a file: asked again then. (It
        // was taken for one that does not run: "devenv /edit" opened the file in it, the cursor at the top.)
        static string? OpenInRunning(string file, int line)
        {
            var clock = Stopwatch.StartNew();
            T Ask<T>(Func<T> call)
            {
                while (true)
                    try
                    {
                        return call();
                    }
                    catch (Exception e) when (IsBusy(e))
                    {
                        if (clock.ElapsedMilliseconds > BusyMs)
                            throw new BusyException();
                        System.Threading.Thread.Sleep(50);
                    }
            }
            try
            {
                var dtes = RunningDtes();
                if (dtes.Count == 0)
                    return null;
                object dte = dtes.Count == 1 ? dtes[0] : WithFile(dtes, file, clock);
                var opened = Ask(() => Call(Get(dte, "ItemOperations"), "OpenFile", file, "{7651A703-06E5-11D1-8EBD-00A0C90F26EA}")); // vsViewKindTextView
                try
                {
                    if (line > 0)
                        Ask(() => Call(Get(Get(opened, "Document"), "Selection"), "GotoLine", line, true)); // that file's, whatever is active
                }
                catch (Exception e) when (e is COMException || e is TargetInvocationException)
                {
                    // No such line any more (the file got shorter since the build): the file is open, where it was.
                }
                var window = Ask(() => Get(dte, "MainWindow"));
                if (window != null)
                    Ask(() => Call(window, "Activate"));
                if (window != null && Ask(() => Get(window, "HWnd")) is int hwnd)
                {
                    // Its window to the front: the viewer is in front (it was clicked), it may hand that on.
                    // Restored only when minimized: SW_RESTORE on a maximized window makes it its normal
                    // size (Visual Studio got smaller with each open).
                    if (IsIconic(new IntPtr(hwnd)))
                        ShowWindow(new IntPtr(hwnd), 9); // SW_RESTORE
                    SetForegroundWindow(new IntPtr(hwnd));
                }
                return "Visual Studio " + Ask(() => Get(dte, "Version"));
            }
            // Gone: started anew instead.
            catch (Exception e) when (e is COMException || e is TargetInvocationException || e is InvalidCastException)
            {
                return null;
            }
        }

        // The instance whose solution has the file (the program's), else the first. A busy one may be the one: asked again, for
        // 2 s (one with a dialog open stays busy).
        static object WithFile(List<object> dtes, string file, Stopwatch clock)
        {
            var open = new List<object>(dtes);
            while (true)
            {
                foreach (var d in open.ToArray())
                    try
                    {
                        if (Call(Get(d, "Solution"), "FindProjectItem", file) != null)
                            return d;
                        open.Remove(d);
                    }
                    catch (Exception e) when (e is COMException || e is TargetInvocationException)
                    {
                        if (!IsBusy(e))
                            open.Remove(d);
                    }
                if (open.Count == 0 || clock.ElapsedMilliseconds > 2000)
                    return dtes[0];
                System.Threading.Thread.Sleep(50);
            }
        }

        const int BusyMs = 10000;

        sealed class BusyException : Exception
        {
        }

        // RPC_E_CALL_REJECTED, RPC_E_SERVERCALL_RETRYLATER.
        static bool IsBusy(Exception e) =>
            (e is TargetInvocationException ? e.InnerException ?? e : e).HResult is unchecked((int)0x80010001) or unchecked((int)0x8001010A);

        static int s_asked;

        /// <summary>
        /// Opens n's source without holding up the window: Visual Studio may be busy for seconds. What happened comes to say, on
        /// the caller's thread; not from one asked before the last (a second click meanwhile).
        /// </summary>
        public static void Open(CallTreeNode n, Action<string> say)
        {
            int asked = System.Threading.Interlocked.Increment(ref s_asked);
            var here = System.Threading.SynchronizationContext.Current;
            var thread = new System.Threading.Thread(() =>
            {
                string done;
                lock (s_one)
                {
                    if (asked != System.Threading.Volatile.Read(ref s_asked))
                        return; // another one asked for meanwhile
                    done = Open(n);
                }
                here?.Post(_ => { if (asked == s_asked) say(done); }, null);
            }) { IsBackground = true, Name = "Go to source" };
            thread.SetApartmentState(System.Threading.ApartmentState.STA); // Visual Studio's objects
            thread.Start();
        }
        static readonly object s_one = new object();

        // Visual Studio may answer with nothing (a file opened in a window without a document): asked of nothing, it is an error
        // of Visual Studio's like any other here.
        static object Answer(object? o, string asked) => o ?? throw new COMException($"Visual Studio gave nothing to ask for {asked}.");

        static object? Get(object? o, string property) =>
            Answer(o, property).GetType().InvokeMember(property, BindingFlags.GetProperty, null, o, null);

        static object? Call(object? o, string method, params object[] arguments) =>
            Answer(o, method).GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, o, arguments);

        [DllImport("ole32.dll")] static extern int GetRunningObjectTable(int reserved, out IRunningObjectTable table);
        [DllImport("ole32.dll")] static extern int CreateBindCtx(int reserved, out IBindCtx context);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);

        // The newest Visual Studio's devenv.exe (vswhere ships with the Visual Studio Installer).
        static string? Devenv()
        {
            if (s_looked)
                return s_devenv;
            s_looked = true;
            string vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
            if (!File.Exists(vswhere))
                return null;
            try
            {
                var start = new ProcessStartInfo(vswhere, "-latest -prerelease -property productPath")
                    { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
                using var process = Process.Start(start);
                if (process == null)
                    return null;
                string path = process.StandardOutput.ReadToEnd().Trim();
                process.WaitForExit(5000);
                s_devenv = path.Length > 0 && File.Exists(path) && path.EndsWith("devenv.exe", StringComparison.OrdinalIgnoreCase) ? path : null;
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
            return s_devenv;
        }
    }
}
