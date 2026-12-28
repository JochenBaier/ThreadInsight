// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using Controls = System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ThreadInsight.Core;

namespace ThreadInsight.App
{
    public partial class MainWindow : Fluent.RibbonWindow
    {
        sealed class ProcessItem
        {
            public ProcessItem(int pid, string name, string? problem, bool ended = false, bool waiting = false)
            {
                Ended = ended;
                Waiting = waiting;
                Pid = pid;
                Name = name;
                Problem = problem;
                Tail = $" ({pid})" + (ended ? " · ended" : waiting && problem == null ? " · no calls yet" : ""); // (its warning says so)
                // A started program's says its name.
                Warning = problem == null || waiting ? problem : $"{name} ({pid}): {problem}{(problem.EndsWith("?", StringComparison.Ordinal) ? "" : ".")}";
            }

            public int Pid { get; }
            public string Name { get; }
            public string? Problem { get; }
            /// <summary>After the name, which is cut when both do not fit.</summary>
            public string Tail { get; }
            /// <summary>Why it can't be attached to: a warning sign in the list, this its tooltip.</summary>
            public string? Warning { get; }
            public string Text => Name + Tail;
            public override string ToString() => Warning == null ? Text : Waiting ? $"{Text}: {Warning}" : Warning; // for a screen reader
            /// <summary>The program the page shows, over: its name is red in the list, it can't be attached to.</summary>
            public bool Ended { get; }
            /// <summary>Started from here, nothing to attach to so far (no call of code with Thread::Insight).</summary>
            public bool Waiting { get; }
        }

        // What the right side shows: the call trees of the threads selected on the left, the
        // parallel stacks of all threads, or their call trees as flame charts.

        readonly StartOptions _options;
        readonly DispatcherTimer _waitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        LiveSession? _session;
        string _attachedName = "process";
        ModelSnapshot? _last;
        // At the first update with threads: the box of a thread kind asked for (--show, --select-thread
        // "kind;n"), else of the first stuck or overdue one.
        string? _autoSelect;
        bool _startJumpDone;

        public MainWindow(StartOptions options)
        {
            _options = options;
            if (_options.SnapshotFile != null || Perf.On) // only then written: its timer (20 a second) ran in every window
                _uiStats = new UiStats(Dispatcher);
            InitializeComponent();
            StateChanged += (s, e) => ShowPulse();
            Stacks.BoxScrolled += (s, e) => HoldWhileScrolling(); // a box's rows scrolled: as the page
            // The mouse busy on the page (moved, wheel, a click): no new page until it rests (a page's build and layout take
            // seconds with Godot's rows all open; between scrolling sideways and down the next scroll waited for it).
            Stacks.PreviewMouseMove += (s, e) => NoteInput();
            Stacks.PreviewMouseWheel += (s, e) => NoteInput();
            Stacks.PreviewMouseDown += (s, e) => NoteInput();
            InitLanes();
            // A row cut off at the recording depth: record 2 more levels from now on.
            Stacks.RecordDeeperRequested += () =>
            {
                if (_session != null)
                    _session.ExtraRecordDepth += 2;
            };
            FreezeButton.Unchecked += (s, e) =>
            {
                if (_frozenLatest is var (session, latest) && session == _session)
                    Show(session, latest);
                ShowState();
            };
            FreezeButton.Checked += (s, e) => ShowState();

            // The wait cursor on every click until the page is drawn again (expand/collapse, closing a
            // box, hiding a library can take seconds in a big program, Godot's editor). All clicks act on the release, on
            // this thread and at once (layout included): the cursor is set before (preview of the release, also in menus),
            // cleared after the next render (Loaded comes after Render); a quick click shows it for a moment only.
            AddHandler(PreviewMouseUpEvent, new System.Windows.Input.MouseButtonEventHandler((s, e) => ShowBusy()), true);
            // Menu items: a class handler runs before the item's own Click handler (the menu's popup is a window of its own).
            EventManager.RegisterClassHandler(typeof(System.Windows.Controls.MenuItem), System.Windows.Controls.MenuItem.ClickEvent,
                new RoutedEventHandler((s, e) => ShowBusy()), true);

            PreviewKeyDown += (s, e) =>
            {
                // Ctrl+F: to the search; F3 and Shift+F3: the next and the match before.
                var modifiers = System.Windows.Input.Keyboard.Modifiers;
                if (e.Key == System.Windows.Input.Key.F && modifiers == System.Windows.Input.ModifierKeys.Control)
                {
                    StacksSearch.Focus();
                    StacksSearch.SelectAll();
                    e.Handled = true;
                    return;
                }
                if (e.Key == System.Windows.Input.Key.F3 && StacksSearch.Text.Trim().Length > 0)
                {
                    SearchOrStep(modifiers == System.Windows.Input.ModifierKeys.Shift ? -1 : 1);
                    e.Handled = true;
                    return;
                }
                // Alt+← / Alt+→: the rows selected before (as Visual Studio's Back / Forward); Alt makes them system keys.
                if (e.Key == System.Windows.Input.Key.System && modifiers == System.Windows.Input.ModifierKeys.Alt &&
                    (e.SystemKey == System.Windows.Input.Key.Left || e.SystemKey == System.Windows.Input.Key.Right))
                {
                    if (e.SystemKey == System.Windows.Input.Key.Left)
                        Stacks.GoBack();
                    else
                        Stacks.GoForward();
                    e.Handled = true;
                    return;
                }
                // F10 comes as a system key (the menu's).
                if (ReplayKey(e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key, System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Shift))
                {
                    e.Handled = true;
                }
            };
            // A test's window (--snapshot) is not the user's: it neither reads nor saves what they set (a check that counted on
            // two boxes in a row got three once the user had made the thread tree narrower).
            double explorerWidth = 0;
            bool recordFromStart = false;
            if (_options.SnapshotFile == null)
                ViewerSettings.Load(out explorerWidth, new Dictionary<string, bool>(), out recordFromStart, out _ownDark);
            SetTextScale(ViewerSettings.TextScale);
            MainRibbon.IsMinimized = ViewerSettings.RibbonMinimized && _options.SnapshotFile == null;
            Stacks.FitWidth = true;
            if (_options.TextSize > 0) // for tests: this run only, the saved size kept
            {
                double saved = ViewerSettings.TextScale;
                SetTextScale(_options.TextSize / 100);
                ViewerSettings.TextScale = saved;
            }
            // The pane has the thread tree too now: not narrower than it needs (a width saved for the libraries alone).
            if (explorerWidth > 0)
                _librariesWidth = Math.Max(explorerWidth, MinExplorer);
            if (_options.SnapshotFile == null)
            {
                // The window and its panels as they were left (its place not: the screens may be others now).
                if (ViewerSettings.WindowSize is { Width: >= 500, Height: >= 350 } size)
                    (Width, Height) = (Math.Min(size.Width, SystemParameters.WorkArea.Width), Math.Min(size.Height, SystemParameters.WorkArea.Height));
                if (ViewerSettings.Maximized)
                    WindowState = WindowState.Maximized;
                if (ViewerSettings.ShowAliases)
                    Stacks.ShowAliases = true;
                if (ViewerSettings.AnimateAll)
                    Stacks.AnimateAll = true;
                double share = Math.Max(0.15, Math.Min(0.9, ViewerSettings.ThreadsShare));
                OverviewRow.Height = new GridLength(share, GridUnitType.Star);
                LibrariesRow.Height = new GridLength(1 - share, GridUnitType.Star);
            }
            Viewport.SizeChanged += (s, e) =>
            {
                if (e.WidthChanged)
                    FitPanels();
            };
            RecordFromStart.IsChecked = recordFromStart;
            // Started by the VS extension: Visual Studio's theme; else the last one chosen (Settings).
            SetTheme(_options.Theme != null ? _options.Theme == "dark" : ViewerSettings.ThemeOfWindows ? WindowsIsDark() : _ownDark);
            FollowWindowsTheme();
            Closing += (s, e) =>
            {
                if (_options.SnapshotFile == null)
                {
                    ViewerSettings.RibbonMinimized = MainRibbon.IsMinimized;
                    if (LibrariesPanel.IsVisible)
                        ViewerSettings.ThreadsShare = OverviewRow.ActualHeight / Math.Max(1, OverviewRow.ActualHeight + LibrariesRow.ActualHeight);
                    ViewerSettings.Maximized = WindowState == WindowState.Maximized;
                    ViewerSettings.WindowSize = RestoreBounds.IsEmpty ? new Size(Width, Height) : RestoreBounds.Size;
                }
            };
            Closed += (s, e) =>
            {
                if (_options.SnapshotFile == null)
                    ViewerSettings.Save(_librariesWidth, new Dictionary<string, bool>(), RecordFromStart.IsChecked == true, _options.Theme != null ? _ownDark : Dark);
            };
            _waitTimer.Tick += (s, e) =>
            {
                CheckForNewProcess();
                CheckStarted();
            };
            Loaded += OnLoaded;
            Closed += (s, e) =>
            {
                Detach();
                LiveSession.WaitForEnding(7000); // the window is gone; the program stops recording, a recording gets its end
            };
        }

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            RefreshProcesses();
            // The status bar shows only what is wrong; its tooltip all the numbers of the events' way.
            var statusTip = new Controls.ToolTip();
            StatusBar.ToolTip = statusTip;
            Controls.ToolTipService.SetInitialShowDelay(StatusBar, 300);
            StatusBar.ToolTipOpening += (s, a) => statusTip.Content = StatusNumbers();
            if (_options.ReplayFile != null)
            {
                // Opened and gone to on threads of their own: each move once the one before has its pages (WhenIdle).
                OpenReplay(_options.ReplayFile, _options.ReplayAt);
                // For tests: steps along the trail, then what it shows as text beside the snapshot.
                for (int i = 0; i < _options.ReplaySteps; i++)
                    WhenIdle(() => Step(true));
                for (int i = 0; i < _options.ReplayBack; i++)
                    WhenIdle(() => Step(false));
                // "kind;function" as a right click on that function's row, then moves: s step, i into, o over, u out, h hand-over, b back.
                WhenIdle(() =>
                {
                    if (_options.ReplayStartAt?.Split(';') is { Length: 2 } start && _replay != null &&
                        _replay.Timeline.Lanes.FirstOrDefault(l => Lanes.NameOf(l).Contains(start[0])) is { } startLane && Lanes.KindOf(startLane) is string startKind)
                        StartTrailAt(startKind, start[1]);
                });
                var moves = new System.Text.StringBuilder();
                foreach (char move in _options.ReplayMoves ?? "")
                {
                    WhenIdle(() =>
                    {
                        if (move == 's') Step(true);
                        else if (move == 'b') Step(false);
                        else if (move == 'i') Manual(t => t.Into(), "end");
                        else if (move == 'o') Manual(t => t.Over(), "end");
                        else if (move == 'u') Manual(t => t.Out(), "no out");
                        else if (move == 'h') Manual(t => t.ToHandOver(), "end");
                    });
                    WhenIdle(() => moves.Append(move).Append(": ").Append(ReplayCaption.Text).Append("\n"));
                }
                WhenIdle(() =>
                {
                    if (moves.Length > 0 && _options.SnapshotFile != null)
                        File.WriteAllText(Path.ChangeExtension(_options.SnapshotFile, ".moves.txt"), moves.ToString());
                    if ((_options.ReplaySteps > 0 || _options.ReplayMoves != null || _options.ReplayStartAt != null) && _options.SnapshotFile != null)
                        Dispatcher.BeginInvoke(new Action(() => File.WriteAllText(Path.ChangeExtension(_options.SnapshotFile, ".trail.txt"),
                            ReplayCaption.Text + "\n" + Stacks.TrailText())), System.Windows.Threading.DispatcherPriority.ContextIdle);
                    if (_options.ReplayLanes != null)
                    {
                        ReplayLanes.IsChecked = true;
                        LanesPanel.Visibility = Visibility.Visible;
                    }
                    var span = _options.ReplayLanes?.Split(',');
                    if (span != null && span.Length >= 3 && span[2] == "open" && _replay != null)
                        Lanes.Open(_replay.Timeline.Lanes.Select(l => l.Thread));
                    if (span != null && span.Length >= 2)
                        Lanes.ZoomTo(TscOf(double.Parse(span[0], System.Globalization.CultureInfo.InvariantCulture)), TscOf(double.Parse(span[1], System.Globalization.CultureInfo.InvariantCulture)));
                });
            }
            _autoSelect = _options.SelectThread ?? _options.Show;
            // The workspace holds what the user chose in the thread tree; a test picture's has boxes from the start.
            Stacks.AutoPick = _options.SnapshotFile != null && _options.TestSteps == null;
            Stacks.OpenAll = _options.StacksOpenAll;
            Stacks.OpenTrees = _options.StacksOpenTrees;
            if (_options.StacksAllBoxes)
                Stacks.ShowIdle = true; // every kind's box (the checks; the All boxes button is gone)
            Stacks.FoldFrames = _options.StacksFold;
            if (_options.StacksBottomUp) // from top to bottom is the default
                Stacks.TopDown = false;
            Stacks.SourceRequested += function => Diagram.SourceOpener.Open(function, SetStatus);
            // The I/O panel on the workspace's right (floating: its own window, the place hidden).
            Stacks.EndpointsDockRequested += panel =>
            {
                if (panel.Parent == EndpointsHost || PanelWidth < MinDockWidth)
                    return;
                EndpointsHost.Child = panel;
                EndpointsSplitterColumn.Width = new GridLength(5);
                EndpointsSplitter.Visibility = Visibility.Visible;
                FitPanels(); // as wide as the user left it, if there is room
                Dispatcher.BeginInvoke(new Action(ShowPanels)); // once it shows its box
            };
            Stacks.EndpointsUndocked += panel =>
            {
                if (EndpointsHost.Child == panel)
                    EndpointsHost.Child = null;
                EndpointsColumn.MinWidth = 0;
                EndpointsColumn.Width = new GridLength(0);
                EndpointsSplitterColumn.Width = new GridLength(0);
                EndpointsSplitter.Visibility = Visibility.Collapsed;
                FitPanels();
                Dispatcher.BeginInvoke(new Action(ShowPanels)); // once it floats, or is closed
            };
            Stacks.Status += SetStatus;
            Stacks.InitExitRequested += module => ShowInitExit(module);
            _chosenTimer.Tick += (s, e) => ChosenEnded(asked: false);
            ProcessBox.SelectionChanged += (s, e) =>
            {
                ShowState(); // the welcome panel's Attach names the one picked
                ProcessHint.Visibility = ProcessBox.SelectedItem == null ? Visibility.Visible : Visibility.Collapsed;
            };
            ProcessHint.Visibility = ProcessBox.SelectedItem == null ? Visibility.Visible : Visibility.Collapsed; // picked before the handler
            // A page's update: the before/after main window follows (it kept After main (0) after the end).
            Stacks.InitExitChanged += (s, e) => _initExit?.Update(Stacks.InitExitCalls, Stacks.ProgramEnded && FreezeButton.IsChecked != true);
            WatchStatus();
            string searchTip = (string)StacksSearchStatus.ToolTip;
            Stacks.SearchChanged += (s, e) =>
            {
                StacksSearchStatus.Text = Stacks.SearchStatus;
                string hint = Stacks.SearchHint; // set only when it changed: an open tooltip stays open
                string tip = hint.Length > 0 ? hint + "\n" + searchTip : searchTip;
                if (!tip.Equals(StacksSearchStatus.ToolTip))
                    StacksSearchStatus.ToolTip = tip;
            };
            Overview.InitExitClicked += module => Stacks.OpenInitExit(module);
            // Threads whose own calls the workspace shows ("Only", a call's own box for one thread): their trees from the session.
            Stacks.ThreadsWanted += ids =>
            {
                if (_session != null)
                    _session.DetailThreads = ids;
            };
            // ... at once: a new list (the same threads), whose update is the page asked for (Asked).
            Stacks.PageRequested += () =>
            {
                if (_session != null)
                    _session.SplitThreads = _splitAsked = _splitThreads.ToList();
            };
            // A thread to a box of its own (its box's threads menu), or back in its kind's box (its own box's ×).
            Stacks.SplitRequested += (thread, own) =>
            {
                _splitThreads.Remove(thread);
                if (own)
                    _splitThreads.Add(thread);
                if (_session != null)
                    _session.SplitThreads = _splitAsked = _splitThreads.ToList(); // a new list: the session sees the change
            };
            if (_options.TestThreads != null)
                Stacks.SplitShown += ms => File.AppendAllText(Path.Combine(Path.GetTempPath(), "threadinsight-testthreads.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + $" own box shown or gone after {ms:0} ms" + Environment.NewLine);
            // A thread's line and its box lit together, from either side.
            Overview.KindHovered += kind => Stacks.HighlightKind(kind);
            Stacks.BoxHovered += kind => Overview.Highlight(kind);
            Stacks.SelectionChanged += ShowSelection;
            // The commands of the main toolbar (and F12): one implementation, grey when they cannot be done.
            void Bind(System.Windows.Input.RoutedCommand command, Action run, Func<bool> can) =>
                CommandBindings.Add(new System.Windows.Input.CommandBinding(command, (s, e) => run(), (s, e) => e.CanExecute = can()));
            Bind(ViewCommands.Back, () => Stacks.GoBack(), () => Stacks.CanGoBack);
            Bind(ViewCommands.Forward, () => Stacks.GoForward(), () => Stacks.CanGoForward);
            Bind(ViewCommands.GoToSource, () => Stacks.Do(Diagram.RowCommand.Source), () => Stacks.CanDo(Diagram.RowCommand.Source));
            Bind(ViewCommands.OwnBox, () => Stacks.Do(Diagram.RowCommand.OwnBox), () => Stacks.CanDo(Diagram.RowCommand.OwnBox));
            Bind(ViewCommands.Copy, () => Stacks.Do(Diagram.RowCommand.Copy), () => Stacks.Selection != null);
            Bind(ViewCommands.HideFunction, () => Stacks.Do(Diagram.RowCommand.Hide), () => Stacks.CanDo(Diagram.RowCommand.Hide));
            Bind(ViewCommands.RestoreHidden, () => Stacks.Do(Diagram.RowCommand.RestoreHidden), () => Stacks.CanDo(Diagram.RowCommand.RestoreHidden));
            IoPanelButton.Checked += OnIoToggled;
            IoPanelButton.Unchecked += OnIoToggled;
            Bind(ViewCommands.Expand, () => Stacks.Do(Diagram.RowCommand.Expand), () => Stacks.CanDo(Diagram.RowCommand.Expand));
            Bind(ViewCommands.Collapse, () => Stacks.Do(Diagram.RowCommand.Collapse), () => Stacks.CanDo(Diagram.RowCommand.Collapse));
            Bind(ViewCommands.ExpandAll, () => Stacks.Do(Diagram.RowCommand.ExpandAll), () => Stacks.CanDo(Diagram.RowCommand.ExpandAll));
            Bind(ViewCommands.CollapseAll, () => Stacks.Do(Diagram.RowCommand.CollapseAll), () => Stacks.CanDo(Diagram.RowCommand.CollapseAll));
            InputBindings.Add(new System.Windows.Input.KeyBinding(ViewCommands.GoToSource, System.Windows.Input.Key.F12, System.Windows.Input.ModifierKeys.None));
            // The mouse's back and forward buttons: through the rows selected before.
            PreviewMouseUp += (s, e) =>
            {
                if (e.ChangedButton == System.Windows.Input.MouseButton.XButton1 && Stacks.CanGoBack)
                    Stacks.GoBack();
                else if (e.ChangedButton == System.Windows.Input.MouseButton.XButton2 && Stacks.CanGoForward)
                    Stacks.GoForward();
                else
                    return;
                e.Handled = true;
            };
            Overview.KindClicked += OnKindClicked;
            Overview.KindOpened += OnKindOpened; // Enter on a line
            Overview.KindMoved += OnKindMoved;
            Overview.EyeClicked += OnEyeClicked;
            Overview.FoldsChanged += ShowThreadsHeader;
            Stacks.HiddenFunctionsChanged += FillLibraryList;
            Stacks.ExpandedChanged += (s, e) => Dispatcher.BeginInvoke(new Action(ShowPanels)); // the levels left to open or fold, once laid out
            // Keep icon-only commands and disabled actions discoverable.
            foreach (var button in LogicalDescendants(MainRibbon).OfType<Fluent.IRibbonControl>().OfType<DependencyObject>())
            {
                Controls.ToolTipService.SetShowOnDisabled(button, true);
                string label = ((Fluent.IRibbonControl)button).Header as string ?? "";
                System.Windows.Automation.AutomationProperties.SetName(button, label.Replace('\u00A0', ' '));
            }
            Stacks.KindRenamed += Overview.Rename;
            Stacks.RatesChanged += Overview.InvalidateVisual;
            Stacks.KindsChanged += (s, e) =>
            {
                Overview.Set(Stacks.Kinds, Stacks.PickedKinds, Stacks.SearchKindMatches, Stacks.ShowIdle);
                ShowThreadsHeader();
                // Before/after main: a box of its own per module, first in the list.
                Overview.SetInitExit(Stacks.InitExitModules);
                ShowPanels();
            };
            if (_options.StacksHide != null) // for tests: these libraries unchecked from the start
            {
                _hiddenLibraries.UnionWith(_options.StacksHide.Split(';'));
                Stacks.SetHiddenLibraries(_hiddenLibraries);
            }
            if (_options.StacksSearch != null)
            {
                StacksSearch.Text = _options.StacksSearch;
                Stacks.Search = _options.StacksSearch; // as Enter
                // For tests: 18 s in, on to the next match (as Enter), which scrolls to it.
                var step = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(18) };
                step.Tick += (s, e) => { step.Stop(); Stacks.SearchStep(1); };
                step.Start();
            }
            if (_options.StacksExpandAll)
            {
                var press = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
                press.Tick += (s, e) => { press.Stop(); Stacks.ExpandAll(); };
                press.Start();
            }
            if (_options.OverviewHeight > 0)
                OverviewRow.Height = new GridLength(_options.OverviewHeight);
            if (_options.TestExpandAll > 0)
            {
                int clicks = 0;
                var clickTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
                clickTimer.Tick += (s, e) =>
                {
                    clickTimer.Interval = TimeSpan.FromSeconds(2);
                    StatusText.Text = Stacks.TestClickExpandAll();
                    if (++clicks >= _options.TestExpandAll)
                        clickTimer.Stop();
                };
                clickTimer.Start();
            }
            // For tests: a box's endpoints window opened and an endpoint selected ("kind;endpoint;seconds"), that many seconds in.
            if (_options.TestEndpoint is string endpoint && endpoint.Split(';') is { Length: 3 or 4 } ep) // a 4th: clicks, keys, the filter
            {
                var endpointTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(double.Parse(ep[2], CultureInfo.InvariantCulture)) };
                endpointTimer.Tick += (s, e) =>
                {
                    endpointTimer.Stop();
                    string done = Stacks.TestEndpoint(ep[0], ep[1], ep.Length > 3 ? ep[3] : null);
                    StatusText.Text = done;
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "threadinsight-testendpoint.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + done + Environment.NewLine);
                };
                endpointTimer.Start();
            }
            // For tests: the before/after main window opened early, kept open (its picture then shows whether it followed).
            if (_options.TestInitExitOpen is double openAt)
            {
                var initTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(openAt) };
                initTimer.Tick += (s, e) =>
                {
                    initTimer.Stop();
                    ShowInitExit(null);
                };
                initTimer.Start();
            }
            // For tests: a box resized as by dragging its corner ("kind;dx;dy;seconds"), that many seconds in.
            if (_options.TestResize is string resize && resize.Split(';') is { Length: 4 } r)
            {
                var resizeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(double.Parse(r[3], CultureInfo.InvariantCulture)) };
                resizeTimer.Tick += (s, e) =>
                {
                    resizeTimer.Stop();
                    string done = Stacks.TestResizeBox(r[0], double.Parse(r[1], CultureInfo.InvariantCulture), double.Parse(r[2], CultureInfo.InvariantCulture));
                    StatusText.Text = done;
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "threadinsight-testresize.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + done + Environment.NewLine);
                };
                resizeTimer.Start();
            }
            if (_options.WindowWidth > 0)
                Width = _options.WindowWidth;
            // For tests: row menu items one after another on a row ("kind;function;+ + − ⊞"), from 12 s in, 2 s apart.
            // For tests: a row selected (as a click), then keys and commands, all at once; what is selected after each step in
            // threadinsight-testselect.log; the window focused on the page (the selection blue, not grey).
            if (_options.TestSelect is string select && select.Split(';') is { Length: 4 } sel)
            {
                var selectTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(double.Parse(sel[0], NumberStyles.Float, CultureInfo.InvariantCulture)) };
                selectTimer.Tick += (s, e) =>
                {
                    selectTimer.Stop();
                    Activate();
                    Stacks.Focus();
                    string done = Stacks.TestSelect(sel[1], sel[2], sel[3].Split(' ').Where(x => x.Length > 0));
                    ShowSelection();
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "threadinsight-testselect.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + done + Environment.NewLine);
                };
                selectTimer.Start();
            }
            if (_options.TestSteps is string testSteps)
                RunTestSteps(testSteps);
            if (_options.TestMenu is string menu && menu.Split(';') is { Length: 3 } m)
            {
                var steps = new Queue<string>(m[2].Split(' ').Where(x => x.Length > 0));
                var menuTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
                menuTimer.Tick += (s, e) =>
                {
                    menuTimer.Interval = TimeSpan.FromSeconds(2);
                    if (steps.Count == 0)
                    {
                        menuTimer.Stop();
                        return;
                    }
                    string done = Stacks.TestRowMenu(m[0], m[1], steps.Dequeue());
                    StatusText.Text = done;
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "threadinsight-testmenu.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + done + Environment.NewLine);
                };
                menuTimer.Start();
            }
            // For tests: the mouse moving over the page from now on, as a hand does after a click (NoteInput).
            void MoveMouse()
            {
                var moving = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                moving.Tick += (s, e) => NoteInput();
                moving.Start();
            }
            if (_options.TestMouse)
                MoveMouse();
            // For tests: items of a box's threads menu clicked (8 s in, 4 s apart); what it listed and did in threadinsight-testthreads.log.
            if (_options.TestThreads is string threads && threads.Split(';') is { Length: >= 2 } tt)
            {
                var items = new Queue<string>(tt.Skip(1));
                var threadsTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                threadsTimer.Tick += (s, e) =>
                {
                    threadsTimer.Interval = TimeSpan.FromSeconds(4);
                    if (items.Count == 0)
                    {
                        threadsTimer.Stop();
                        return;
                    }
                    string item = items.Dequeue();
                    string done;
                    if (item == "mouse")
                    {
                        MoveMouse();
                        done = "the mouse moves on over the page";
                    }
                    else
                        done = Stacks.TestThreadsMenu(tt[0], item);
                    StatusText.Text = done;
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "threadinsight-testthreads.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + done + Environment.NewLine);
                };
                threadsTimer.Start();
            }
            // For tests: an own box for a call (12 s in), then its kind's box closed (15 s in).
            if (_options.TestOwn is string own && own.Split(';') is { Length: >= 2 } parts)
            {
                var ownTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(12) };
                bool opened = false;
                ownTimer.Tick += (s, e) =>
                {
                    if (!opened)
                    {
                        StatusText.Text = Stacks.TestOwnBox(parts[0], parts[1]);
                        opened = true;
                        ownTimer.Interval = TimeSpan.FromSeconds(3);
                        return;
                    }
                    StatusText.Text = Stacks.TestCloseBox(parts[0], parts.Length > 2 && parts[2] == "own");
                    ownTimer.Stop();
                };
                ownTimer.Start();
            }
            // For tests: "name@seconds[,seconds...]": a click on that kind's eye in the left pane at each time ("row:name": on its line),
            // what it did to %TEMP%\threadinsight-testclick.log.
            // For tests: keys pressed one after the other (0.4 s apart) from the thread filter on, as typed: each to the element
            // with the focus then; what the list's cursor and the workspace are after each in threadinsight-testkeys.log.
            if (_options.TestKeys is string testKeys && testKeys.Split(':') is { Length: 2 } tk)
            {
                var keys = new Queue<System.Windows.Input.Key>(tk[1].Split(',').Select(k => (System.Windows.Input.Key)Enum.Parse(typeof(System.Windows.Input.Key), k.Trim())));
                var keyTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(double.Parse(tk[0], NumberStyles.Float, CultureInfo.InvariantCulture)) };
                bool first = true;
                keyTimer.Tick += (s, e) =>
                {
                    if (first)
                    {
                        first = false;
                        Activate();
                        ThreadsFilter.Focus();
                        keyTimer.Interval = TimeSpan.FromSeconds(0.4);
                        return;
                    }
                    var key = keys.Dequeue();
                    var target = System.Windows.Input.Keyboard.FocusedElement as UIElement ?? ThreadsFilter;
                    var source = PresentationSource.FromVisual(this);
                    var down = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                    target.RaiseEvent(down);
                    if (!down.Handled)
                        target.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });
                    string done = $"{key}: to {target.GetType().Name}, cursor {Overview.Selected ?? "-"}, list focused {Overview.IsKeyboardFocused}, " +
                        $"boxes {string.Join(" ", Stacks.Kinds.Where(k => Stacks.HasBox(k.Kind)).Select(k => Diagram.ParallelStacksView.ShortName(k.Kind)))}";
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "threadinsight-testkeys.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + done + Environment.NewLine);
                    if (keys.Count == 0)
                        keyTimer.Stop();
                };
                keyTimer.Start();
            }
            // For tests: the ribbon at a tab ("Home"), folded ("min"), or the settings over it ("settings": a picture of the
            // dialog beside the snapshot, 3 s in).
            foreach (string show in (_options.TestRibbon ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                if (show == "min")
                    MainRibbon.IsMinimized = true;
                else if (MainRibbon.Tabs.FirstOrDefault(t => Equals(t.Header, show)) is Fluent.RibbonTabItem tab)
                    MainRibbon.SelectedTabItem = tab;
                else if (show == "settings" && _options.SnapshotFile is string snapshotFile)
                {
                    var settingsTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    settingsTimer.Tick += (s, e) =>
                    {
                        settingsTimer.Stop();
                        ShowSettings(d =>
                        {
                            Save((FrameworkElement)d.Content, Path.ChangeExtension(snapshotFile, null) + "_settings.png");
                            d.Close();
                        });
                    };
                    settingsTimer.Start();
                }
            if (_options.TestClickKind is string clickKind && clickKind.Split('@') is { Length: 2 } ck)
            {
                var times = new Queue<double>(ck[1].Split(',').Select(t => double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture)));
                var started = DateTime.Now;
                var kindTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(times.Peek()) };
                kindTimer.Tick += (s, e) =>
                {
                    kindTimer.Stop();
                    times.Dequeue();
                    bool line = ck[0].StartsWith("row:", StringComparison.Ordinal);
                    var kind = Stacks.Kinds.FirstOrDefault(k => k.Kind.Contains(line ? ck[0].Substring(4) : ck[0]));
                    string done = kind == null ? $"click kind: no {ck[0]}" : "";
                    if (kind != null)
                    {
                        if (line)
                            OnKindClicked(kind.Kind);
                        else
                            OnEyeClicked(kind.Kind);
                        done = $"click kind: {kind.Kind} (dead {kind.Dead}), picked {Stacks.IsPicked(kind.Kind)}, box {Stacks.HasBox(kind.Kind)}";
                    }
                    StatusText.Text = done;
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "threadinsight-testclick.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + done + Environment.NewLine);
                    if (times.Count > 0)
                    {
                        kindTimer.Interval = TimeSpan.FromSeconds(Math.Max(0.1, times.Peek() - (DateTime.Now - started).TotalSeconds));
                        kindTimer.Start();
                    }
                };
                kindTimer.Start();
            }
            if (_options.PickKind != null)
            {
                // For tests: picked as soon as a kind of that name is there (a timer at 15 s missed it: the kinds came later).
                string? pending = _options.PickKind;
                Stacks.KindsChanged += (s, e) =>
                {
                    if (pending == null)
                        return;
                    var kinds = Stacks.Kinds.Where(k => k.Kind.Contains(pending)).Select(k => k.Kind).ToList();
                    if (kinds.Count == 0)
                        return;
                    pending = null;
                    Dispatcher.BeginInvoke(new Action(() => { foreach (var kind in kinds) Stacks.EnsurePicked(kind); }));
                };
            }
            if (!double.IsNaN(_options.ResetAt))
            {
                var resetTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(_options.ResetAt) };
                resetTimer.Tick += (s, e) => { resetTimer.Stop(); WaitBox.IsChecked = true; OnReset(this, new RoutedEventArgs()); };
                resetTimer.Start();
            }
            if (_options.StacksLevelSteps is string levelSteps)
            {
                // "30:++-": from 30 s (else 10 s); "30/6:++-": a step every 6 s (else 2 s).
                double first = 10, every = 2;
                if (levelSteps.IndexOf(':') is int colon && colon > 0)
                {
                    var times = levelSteps.Substring(0, colon).Split('/');
                    first = double.Parse(times[0], System.Globalization.CultureInfo.InvariantCulture);
                    if (times.Length > 1)
                        every = double.Parse(times[1], System.Globalization.CultureInfo.InvariantCulture);
                    levelSteps = levelSteps.Substring(colon + 1);
                }
                int at = 0;
                var press = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(first) };
                press.Tick += (s, e) =>
                {
                    press.Interval = TimeSpan.FromSeconds(every);
                    if (at >= levelSteps.Length) { press.Stop(); return; }
                    if (levelSteps[at++] == '+') Stacks.ExpandLevel(); else Stacks.CollapseLevel();
                };
                press.Start();
            }
            if (_options.StacksCollapseAll)
            {
                var press = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
                press.Tick += (s, e) => { press.Stop(); Stacks.CollapseAll(); };
                press.Start();
            }
            if (_options.StacksAnimate)
                Stacks.AnimateAll = true;
            ListenForNextProgram(); // also in a viewer opened on its own (Open Thread::Insight)
            if (_options.Pid is int pid)
                Attach(pid);
            else if (_options.Wait)
            {
                WaitBox.IsChecked = true;
                StartWaiting();
            }
            if (_options.SnapshotFile != null)
            {
                // Several times ("21;23;25") give file_1.png, file_2.png, ...; the last one also dumps and closes.
                var started = DateTime.Now;
                int next = 0;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                bool jumped = double.IsNaN(_options.StacksJumpAt);
                timer.Tick += (s, a) =>
                {
                    // A replay counts from when it is opened, gone to and its test moves made (they run on threads of their own).
                    if (_replay != null || _options.ReplayFile != null)
                        if (Busy || _whenIdle.Count > 0)
                        {
                            started = DateTime.Now;
                            return;
                        }
                    if (!jumped && (DateTime.Now - started).TotalSeconds >= _options.StacksJumpAt)
                    {
                        jumped = true;
                        File.WriteAllText(Path.ChangeExtension(_options.SnapshotFile, ".jump.txt"), Stacks.JumpFirstLink());
                    }
                    if (!double.IsNaN(_options.StacksScroll) && Math.Abs(StacksScroll.VerticalOffset - _options.StacksScroll) > 0.5
                        && StacksScroll.ScrollableHeight >= _options.StacksScroll)
                        StacksScroll.ScrollToVerticalOffset(_options.StacksScroll);
                    if ((DateTime.Now - started).TotalSeconds < _options.SnapshotAfter[next])
                        return;
                    string file = _options.SnapshotAfter.Count == 1 ? _options.SnapshotFile
                        : Path.Combine(Path.GetDirectoryName(_options.SnapshotFile) ?? "",
                            $"{Path.GetFileNameWithoutExtension(_options.SnapshotFile)}_{next + 1}{Path.GetExtension(_options.SnapshotFile)}");
                    SaveSnapshot(file);
                    if (_options.DumpFile != null && _options.SnapshotAfter.Count > 1)
                        File.WriteAllText(Path.Combine(Path.GetDirectoryName(_options.DumpFile) ?? "",
                            $"{Path.GetFileNameWithoutExtension(_options.DumpFile)}_{next + 1}{Path.GetExtension(_options.DumpFile)}"),
                            DescribeFlows());
                    if (++next < _options.SnapshotAfter.Count)
                        return;
                    timer.Stop();
                    if (_options.DumpFile != null)
                        File.WriteAllText(_options.DumpFile, DescribeFlows());
                    Close();
                };
                timer.Start();
            }
        }

        // The program chosen while none is attached to: no session tells its end, and it stayed in the list (Detach, the program
        // closed: Attach said that it has no Thread::Insight).
        (ProcessWatch Watch, ProcessItem Item)? _chosenWatch;
        readonly DispatcherTimer _chosenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };

        void WatchChosen()
        {
            var item = _session is { Exit: null } ? null : Chosen;
            if (item?.Pid == _chosenWatch?.Item.Pid)
                return;
            _chosenWatch?.Watch.Dispose();
            _chosenWatch = item != null && ProcessWatch.Open(item.Pid) is ProcessWatch watch ? (watch, item) : null;
            _chosenTimer.IsEnabled = _chosenWatch != null;
        }

        // It ended: out of the list. False: it runs. Not asked for (the timer): not while the list is open, and the status bar
        // goes on saying that a program is waited for.
        bool ChosenEnded(bool asked)
        {
            if (!asked && ProcessBox.IsDropDownOpen)
                return false;
            if (_chosenWatch is not var (watch, item) || !watch.HasExited)
                return false;
            RefreshProcesses(gone: item.Pid);
            if (asked || _wait == null)
                SetStatus($"{item.Name} (pid {item.Pid}) has ended.");
            return true;
        }

        void RefreshProcesses(int? gone = null, bool asked = false)
        {
            // The program shown stays in the list after its end (Windows may still list it for a moment, or not at all).
            int? ended = _session is { Exit: not null } session ? session.Pid : null;
            var items = SharedBlock.FindProcesses()
                .Where(p => p.Pid != ended && p.Pid != gone && !(p.Problem != null && p.Pid == _started?.Process.Id)) // started: waited for, below
                .Select(p => new ProcessItem(p.Pid, p.Name, p.Problem))
                .OrderBy(i => i.Problem != null)
                .ToList();
            if (ended is int shown)
                items.Insert(0, new ProcessItem(shown, _attachedName, null, ended: true));
            if (_started is var (process, name, _) && !process.HasExited && items.All(i => i.Pid != process.Id))
                items.Insert(0, new ProcessItem(process.Id, Path.GetFileNameWithoutExtension(name), _startedNote, waiting: true));
            if (items.Count == 0 && _session == null && (asked || _wait == null)) // (waiting: said already)
                SetStatus("No program with Thread::Insight found. Is it running? Was it rebuilt (Rebuild, not Build) after " +
                    "Thread::Insight was enabled, in the configuration you run (Debug|x64)? 32-bit programs can't be watched.");
            ProcessBox.ItemsSource = items;
            // The one attached to, else the one just started, else the one shown until its end.
            ProcessBox.SelectedItem = (_session is { Exit: null } ? null : items.FirstOrDefault(i => i.Waiting)) ??
                items.FirstOrDefault(i => i.Pid == _session?.Pid) ?? items.FirstOrDefault();
            ShowState();
        }

        // The program chosen in the list, if it can be attached to.
        ProcessItem? Chosen => ProcessBox.SelectedItem is ProcessItem { Ended: false, Waiting: false } item ? item : null;

        void OnRefresh(object sender, RoutedEventArgs e) => RefreshProcesses(asked: true);

        // The list opened: looked up again, the program chosen kept (it went to the first one listed).
        void OnProcessListOpened(object? sender, EventArgs e)
        {
            int? chosen = (ProcessBox.SelectedItem as ProcessItem)?.Pid;
            RefreshProcesses();
            if (chosen is int pid && ProcessBox.ItemsSource is IEnumerable<ProcessItem> items && items.FirstOrDefault(i => i.Pid == pid) is ProcessItem same)
                ProcessBox.SelectedItem = same;
        }

        // The session owns the checked state, including auto attach, failure and process exit.
        void OnAttachOrDetach(object sender, RoutedEventArgs e)
        {
            if (_session is { Exit: null })
                OnDetach(sender, e);
            else
            {
                AttachButton.IsChecked = false;
                OnAttach(sender, e);
            }
        }

        void ShowAttached()
        {
            bool live = _session is { Exit: null };
            AttachButton.IsChecked = live;
            // What a click does (it said "Attach" also while attached).
            AttachButton.Header = live ? "Detach" : "Attach";
            foreach (var icon in new[] { AttachIcon, AttachLargeIcon })
            {
                icon.Kind = live ? "Stop" : "Attach";
                icon.SetResourceReference(Diagram.AppIcon.ForegroundProperty, live ? "Lv.Stop" : "Lv.Play");
            }
            AttachButton.ToolTip = live ? "Detach: the program runs on, nearly at full speed again" : "Attach to the program chosen";
            DetachMenu.IsEnabled = live;
            ShowState();
        }

        // The badge on the command bar's right and the welcome panel: what the viewer is doing now.
        // Nothing pulses on a page that stands still (frozen, ended, detached), nor in a minimized window.
        void ShowPulse()
        {
            bool on = WindowState != WindowState.Minimized && FreezeButton.IsChecked != true &&
                (_session is { Exit: null } || ReplayBar.Visibility == Visibility.Visible);
            Stacks.SetPulse(on);
            Overview.SetPulse(on);
        }

        string? _processTip; // the list's own tooltip, while the program chosen has no warning
        string? _startTip;   // the same of Start, while nothing is attached

        void ShowState()
        {
            ShowPulse();
            WatchChosen();
            string text, brush, tip;
            if (FreezeButton.IsChecked == true && _session != null)
                (text, brush, tip) = ("Frozen", "Lv.Frozen", "The page stays as it is; the program runs on. Freeze off: on to the latest");
            else if (_session is { Exit: null })
                (text, brush, tip) = ("Running", "Lv.Live", $"Attached to {_attachedName} (pid {_session.Pid}): the page follows the program");
            else if (_started is var (_, starting, _))
                (text, brush, tip) = ("Waiting", "Lv.Waiting", _startedNote ?? $"Waiting for {starting}'s first call of code with Thread::Insight");
            else if (WaitBox.IsChecked == true) // also with an ended program's page in view: the next start is what comes
                (text, brush, tip) = ("Waiting", "Lv.Waiting", "Waiting for the next program with Thread::Insight to start");
            else if (_session != null)
            {
                // Grey for a clean end, red for a failure.
                // As the exit banner: red also for an unknown exit code.
                var exit = _session.Exit;
                bool red = exit == null || exit.Failed || exit.Code == null;
                (text, brush, tip) = (exit?.Failed == true ? "Failed" : "Ended", red ? "Lv.Ended" : "Lv.Idle",
                    $"{_attachedName} ended (exit code {exit?.CodeText ?? "unknown"}): the page shows it as it was at its end");
            }
            else if (_last != null)
                (text, brush, tip) = ("Detached", "Lv.Idle", "Not attached: the page shows the program as it was when detached");
            else
                (text, brush, tip) = ("Not attached", "Lv.Idle", "No program attached");
            StateText.Text = text;
            StateBadge.ToolTip = tip;
            _processTip ??= (string)ProcessBox.ToolTip;
            ProcessBox.ToolTip = (ProcessBox.SelectedItem as ProcessItem)?.Warning ?? _processTip;
            // Attach: a program is chosen (Detach: one runs).
            AttachButton.IsEnabled = _session is { Exit: null } || Chosen != null;
            AttachMenu.IsEnabled = _session is not { Exit: null } && Chosen != null;
            // Start: not while attached (the program shown would be detached from); also with an ended program's page.
            bool attached = _session is { Exit: null };
            StartMenu.IsEnabled = StartButton.IsEnabled = !attached;
            _startTip ??= (string)StartButton.ToolTip;
            StartMenu.ToolTip = StartButton.ToolTip = attached ? "Detach first, then start another program" : _startTip;
            ResetMenu.IsEnabled = ResetButton.IsEnabled = _session != null || _last != null; // a page to clear
            // Freeze only while a program runs (on: it can always be turned off).
            FreezeButton.IsEnabled = _session is { Exit: null } || FreezeButton.IsChecked == true;
            StateBadge.SetResourceReference(Controls.Border.BorderBrushProperty, brush);
            StateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brush);
            // The welcome panel: nothing attached and no page (a detached or ended program's page stays in view).
            bool welcome = _session == null && _last == null && ReplayBar.Visibility != Visibility.Visible;
            WelcomePanel.Visibility = welcome ? Visibility.Visible : Visibility.Collapsed;
            if (!welcome)
                return;
            bool waiting = WaitBox.IsChecked == true;
            var chosen = Chosen;
            WelcomeTitle.Text = waiting ? "Waiting for the next start" : "No program attached";
            WelcomeText.Text = waiting
                ? "The next program with Thread::Insight that starts is attached to from its first call (F5 in Visual Studio)."
                : chosen != null
                    ? "Attach to a running program built with Thread::Insight, or wait for the next one to start (F5 in Visual Studio)."
                    : "No program with Thread::Insight is running. Start one (a Debug build with Thread::Insight enabled), or wait for the next one to start.";
            if (_started is var (_, startedName, _))
            {
                WelcomeTitle.Text = $"Waiting for {startedName}";
                WelcomeText.Text = _startedNote ?? "It is attached to at its first call of code with Thread::Insight.";
            }
            else if (!waiting && chosen?.Warning is string warning)
                WelcomeText.Text = warning;
            WelcomeAttach.Visibility = chosen is { Warning: null } && !waiting ? Visibility.Visible : Visibility.Collapsed;
            WelcomeAttachText.Text = chosen != null ? $"Attach to {chosen.Name}" : "Attach";
            WelcomeWaitText.Text = waiting ? "Stop auto attach" : "Auto attach";
        }

        // The before/after main window (one: another request brings it anew); after a theme switch made anew in the new theme.
        Diagram.InitExitWindow? _initExit;
        string? _initExitModule;

        void ShowInitExit(string? module)
        {
            _initExit?.Close();
            var window = new Diagram.InitExitWindow(Stacks.InitExitCalls, module, Stacks.ProgramEnded && FreezeButton.IsChecked != true) { Owner = this };
            window.Closed += (s, e) =>
            {
                if (_initExit == window)
                    _initExit = null;
            };
            _initExit = window;
            _initExitModule = module;
            window.Show();
        }

        /// <summary>The dialogs open made anew in the theme now (their colours are the theme's when made).</summary>
        void RestyleDialogs()
        {
            Stacks.RestyleEndpoints();
            if (_initExit != null)
                ShowInitExit(_initExitModule);
        }

        // A thread clicked in the list: selected and its box gone to (shown if it was not); clicked again, the selected one: its
        // box closed, as its eye does.
        void OnKindClicked(string kind)
        {
            if (Stacks.IsKindSelected(kind))
                OnEyeClicked(kind);
            else
                OnKindOpened(kind);
        }

        // Also with Enter: its box shown if it was not, selected without picking an arbitrary function in it.
        void OnKindOpened(string kind)
        {
            Stacks.EnsurePicked(kind);
            Stacks.SelectKind(kind);
            Overview.Selected = kind; // also without a row to select
            if (Stacks.HasBox(kind))
                Stacks.RevealKind(kind);
            else
                NoBox(kind);
        }

        // With the arrow keys: no box is added by passing over a line.
        void OnKindMoved(string kind)
        {
            Stacks.SelectKind(kind);
            Overview.Selected = kind;
            if (Stacks.HasBox(kind))
                Stacks.RevealKind(kind);
        }

        // A line's eye: its box shown or hidden. The selected row's box hidden: none is selected (the ribbon's commands would mean
        // something not in view).
        void OnEyeClicked(string kind)
        {
            Stacks.TogglePick(kind);
            if (!Stacks.IsPicked(kind))
            {
                if (Stacks.SelectedKind is string selected && ThreadCallTree.WholeKind(selected) == kind)
                    Stacks.ClearSelection();
            }
            else if (!Stacks.HasBox(kind))
                NoBox(kind);
        }

        // Shown and still no box (an ended kind whose calls are not kept any more): said, not nothing at all.
        void NoBox(string kind) =>
            SetStatus($"{Diagram.ParallelStacksView.ShortName(kind)}: no box: no calls of it are kept now (its threads ended).");

        // What the page does not have, the most seen in this session (they only grow; a page that has them no more still had
        // them): events lost, calls without a row (per thread), calls not counted, threads not seen.
        (ulong Lost, long NoRow, ulong NotCounted, long NotSeen, ulong LeftOut, long Late) _gaps;

        // The selected row's commands (grey when they cannot be done) and its function in the status bar.
        void ShowSelection()
        {
            var s = Stacks.Selection;
            if ((s?.Kind ?? Stacks.SelectedKind) is string kind)
                Overview.Selected = kind; // the list follows the workspace
            System.Windows.Input.CommandManager.InvalidateRequerySuggested(); // the toolbar's commands grey or not
            if (s == null)
            {
                SelectionText.Text = "";
                SelectionText.ToolTip = null;
                return;
            }
            string where = Diagram.ParallelStacksView.SourceText(s) ?? "no source";
            SelectionText.Text = $"{Diagram.ParallelStacksView.ShortName(s.Node.Function)} · {where}" + (s.Shown ? "" : " · folded away");
            SelectionText.ToolTip = s.Node.Function + "\n" + ((s.Source ?? s.Node).SourceFile ?? "no source known") + "\nthread: " + s.Kind;
        }

        // Mirror the I/O panel even when opened from a box or closed in its floating window.
        void OnIoToggled(object sender, RoutedEventArgs e)
        {
            if (IoPanelButton.IsChecked == (Stacks.EndpointsShown != null))
                return;
            if (Stacks.EndpointsShown != null)
                Stacks.CloseEndpoints();
            else if (Stacks.EndpointsBox(Stacks.SelectedBoxKey) is string box)
                Stacks.OpenEndpoints(box);
            ShowPanels();
        }

        static IEnumerable<DependencyObject> LogicalDescendants(DependencyObject of) =>
            LogicalTreeHelper.GetChildren(of).OfType<DependencyObject>().SelectMany(c => LogicalDescendants(c).Prepend(c));

        // The panels' buttons as the panels are; grey where there is nothing to show.
        void ShowPanels()
        {
            ExpandButton.IsEnabled = Stacks.CanExpandLevel;
            CollapseButton.IsEnabled = Stacks.CanCollapseLevel;
            bool io = Stacks.EndpointsShown != null;
            IoPanelButton.IsChecked = io;
            IoPanelButton.IsEnabled = io || Stacks.EndpointsBox(null) != null;
            InitExitButton.IsEnabled = Stacks.InitExitModules.Count > 0;
        }

        void OnInitExit(object sender, RoutedEventArgs e) => Stacks.OpenInitExit(null);

        void SetAllLibraries(bool shown)
        {
            foreach (string name in _libraries.Keys)
                if (shown)
                {
                    _hiddenLibraries.Remove(name);
                    _shownLibraries.Add(name);
                }
                else
                {
                    _hiddenLibraries.Add(name);
                    _shownLibraries.Remove(name);
                }
            FillLibraryList();
            Stacks.SetHiddenLibraries(_hiddenLibraries);
            if (_last != null)
                ShowStory(_last.Story);
        }

        void ShowGaps(ModelSnapshot snapshot)
        {
            long noRow = Stacks.NotShownByKind.Values.Sum();
            _gaps = (Math.Max(_gaps.Lost, snapshot.Story.LostEvents), Math.Max(_gaps.NoRow, noRow), Math.Max(_gaps.NotCounted, snapshot.Dropped),
                Math.Max(_gaps.NotSeen, snapshot.OverflowThreads), Math.Max(_gaps.LeftOut, snapshot.Story.UnknownKindEvents), Math.Max(_gaps.Late, (long)snapshot.Story.WakesTooLate));
            var parts = new List<string>();
            if (_gaps.Lost > 0)
                parts.Add($"{_gaps.Lost:N0} events lost");
            if (_gaps.LeftOut > 0)
                parts.Add($"{_gaps.LeftOut:N0} events left out");
            if (_gaps.NoRow > 0)
                parts.Add($"{_gaps.NoRow:N0} calls without a row");
            if (_gaps.NotCounted > 0)
                parts.Add($"{_gaps.NotCounted:N0} calls not counted");
            if (_gaps.NotSeen > 0)
                parts.Add($"{_gaps.NotSeen:N0} threads not seen");
            if (_gaps.Late > 0)
                parts.Add($"{_gaps.Late:N0} late signals");
            // Before the rest (not cut off at the end).
            LostText.Text = string.Join(" · ", parts);
            LostPanel.ToolTip = parts.Count > 0 ? "Data not complete. Click: what each means, and where" : null;
            LostPanel.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // The gaps, each with what it means; a thread with calls without a row: a click shows its box.
        void OnGapsClicked(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            var menu = new Controls.ContextMenu { PlacementTarget = LostPanel, Placement = Controls.Primitives.PlacementMode.Top };
            void Item(string header, string tip, Action? click = null)
            {
                var item = new Controls.MenuItem { Header = header, ToolTip = tip };
                if (click != null)
                    item.Click += (s, a) => click();
                menu.Items.Add(item);
            }
            if (_gaps.Lost > 0)
                Item($"{_gaps.Lost:N0} events lost", "The program wrote events faster than the viewer read them (its ring overflowed): the call trees have gaps, their counts and order too.");
            if (_gaps.LeftOut > 0)
                Item($"{_gaps.LeftOut:N0} events left out", "Read, but it was not known in time what their thread does (which box it belongs to): they are missing in the call trees.");
            if (_gaps.NoRow > 0)
            {
                Item($"{_gaps.NoRow:N0} calls without a row", "A thread's call tree is full (its row limit): further functions are counted under their caller, without rows of their own.");
                foreach (var (kind, count) in Stacks.NotShownByKind.OrderByDescending(x => x.Value))
                    Item($"    {Diagram.ParallelStacksView.ShortName(kind)}: {count:N0}", "Show its box", () =>
                    {
                        Stacks.EnsurePicked(kind);
                        Stacks.RevealKind(kind);
                    });
            }
            if (_gaps.NotCounted > 0)
                Item($"{_gaps.NotCounted:N0} calls not counted", "A thread's pair table had no room: these calls are missing from the counts (no events were lost).");
            if (_gaps.NotSeen > 0)
                Item($"{_gaps.NotSeen:N0} threads not seen", "No slot was free when they started: their calls are not recorded at all.");
            if (_gaps.Late > 0)
                Item($"{_gaps.Late:N0} late signals", "Signals or waits read too late: who woke whom may be wrong there. No calls are missing.");
            menu.IsOpen = true;
            e.Handled = true;
        }

        // Threads and Libraries stay in the window. Float I/O when three columns would obscure the calls.
        const double MinWorkspace = 340, MinExplorer = 210, MinIoPanel = 300, SplitterWidth = 5;
        const double MinDockWidth = MinExplorer + MinWorkspace + MinIoPanel + 2 * SplitterWidth;
        double _librariesWidth = 320;
        double PanelWidth => Viewport.ActualWidth / RootPanel.LayoutTransform.Value.M11;

        void FitPanels(bool asked = false)
        {
            double total = PanelWidth;
            if (total <= 0)
                return;
            if (EndpointsHost.Child is Diagram.EndpointsPanel docked && total < MinDockWidth)
            {
                docked.Float(); // undocking calls FitPanels again
                return;
            }

            bool io = EndpointsHost.Child != null;
            double minLeft = Math.Min(MinExplorer, Math.Max(135, total * 0.38));
            double minimum = Math.Min(MinWorkspace, Math.Max(0, total - minLeft - SplitterWidth));
            double room = Math.Max(minimum, Math.Min(asked ? MinWorkspace : 440, total - minLeft - SplitterWidth - (io ? MinIoPanel + SplitterWidth : 0)));
            double right = io ? Math.Clamp(ViewerSettings.IoPanelWidth, MinIoPanel, Math.Max(MinIoPanel, total - room - minLeft - 2 * SplitterWidth)) + SplitterWidth : 0;
            double left = Math.Clamp(_librariesWidth, minLeft, Math.Max(minLeft, total - room - right - SplitterWidth));
            ExplorerColumn.MinWidth = minLeft;
            ExplorerColumn.Width = new GridLength(left);
            EndpointsColumn.MinWidth = io ? MinIoPanel : 0;
            EndpointsColumn.Width = new GridLength(io ? right - SplitterWidth : 0);
            WorkspaceColumn.MinWidth = minimum + right;
            StacksColumn.MinWidth = minimum;
            bool narrow = total - left - SplitterWidth < 350;
            WelcomeCard.Margin = new Thickness(narrow ? 6 : 24);
            WelcomeCard.Padding = narrow ? new Thickness(10) : new Thickness(28, 22, 28, 24);
        }

        // A splitter let go: the widths chosen (remembered).
        void OnPanelDragged(object sender, Controls.Primitives.DragCompletedEventArgs e)
        {
            if (sender == ExplorerSplitter)
                _librariesWidth = ExplorerColumn.ActualWidth;
            else if (EndpointsHost.Child != null)
                ViewerSettings.IoPanelWidth = EndpointsColumn.ActualWidth;
            FitPanels(asked: true);
        }

        void OnWelcomeWait(object sender, RoutedEventArgs e)
        {
            WaitBox.IsChecked = WaitBox.IsChecked != true;
            OnWaitChanged(sender, e);
        }

        // A message in the status bar: short (its first sentence, at most a line); all of it in the bar's tooltip (the messages were long explanations).
        string? _statusMore;
        string? _statusOwn; // the text SetStatus or ShowStatus put there: another one (set directly) drops their notes

        void WatchStatus() => System.ComponentModel.DependencyPropertyDescriptor.FromProperty(Controls.TextBlock.TextProperty, typeof(Controls.TextBlock))
            .AddValueChanged(StatusText, (s, e) =>
            {
                if (StatusText.Text != _statusOwn)
                {
                    _statusMore = null;
                    _statusNotes = new List<string>();
                }
            });

        void SetStatus(string text)
        {
            string shortText = text;
            int stop = text.IndexOf(". ", StringComparison.Ordinal);
            if (stop > 0 && stop < text.Length - 2)
                shortText = text.Substring(0, stop + 1);
            if (shortText.Length > 120)
                shortText = shortText.Substring(0, 117).TrimEnd() + "…";
            _statusOwn = shortText;
            _statusMore = shortText != text ? text : null;
            _statusNotes = new List<string>(); // the live line's notes are not this message's
            StatusText.Text = shortText;
        }

        void OnAttach(object sender, RoutedEventArgs e)
        {
            if (Chosen is not ProcessItem item || ChosenEnded(asked: true))
                return;
            if (item.Problem != null && SharedBlock.TryOpen(item.Pid) == null)
            {
                InfoDialog.Show(this, "Thread::Insight", item.Warning ?? item.Text, warning: true);
                return;
            }
            Attach(item.Pid);
        }


        void OnDetach(object sender, RoutedEventArgs e)
        {
            Detach();
            WaitAgain();
        }

        // Reset: the viewer as just started: the page, the picks, the counts, what is hidden, folded, searched and filtered, all
        // forgotten. With Auto attach on, a program that runs is attached to again (only what happens from now on is shown: for a
        // breakpoint stop there, Reset, continue), else the next one that starts. Settings (theme, text size) stay.
        void OnReset(object sender, RoutedEventArgs e)
        {
            int? running = _session is { Exit: null } live ? live.Pid : null;
            Detach();
            CloseReplay();
            ResetWindow();
            if (WaitBox.IsChecked == true && running is int pid)
                Attach(pid, reset: true);
            else
            {
                RefreshProcesses();
                WaitAgain();
            }
            if (_session != null)
                SetStatus($"Reset, attached to {_attachedName} (pid {_session.Pid}) again: its counts start at 0 now.");
            else if (WaitBox.IsChecked != true)
                SetStatus("Reset: no program attached.");
        }

        // The window without a program and without what the user chose in it.
        void ResetWindow()
        {
            _initExit?.Close();
            FreezeButton.IsChecked = false;
            _last = null;
            _frozenLatest = null;
            lock (_pendingLock)
            {
                _pending = null;
                _pendingNodes = null;
            }
            _shownPid = 0;
            _pageSession = null;
            _numbersShown = null;
            _gaps = default;
            _splitThreads.Clear();
            StacksSearch.Text = "";
            ThreadsFilter.Text = "";
            Stacks.Reset(); // closes the I/O panel too
            Stacks.ProgramEnded = false;
            Overview.Reset();
            _libraries.Clear();
            _hiddenLibraries.Clear();
            _shownLibraries.Clear();
            Stacks.SetHiddenLibraries(_hiddenLibraries);
            FillLibraryList();
            SelectionText.Text = "";
            _summaryStory = null;
            StacksSummary.Text = "";
            ExitBanner.Visibility = OverloadBanner.Visibility = PlainExeBanner.Visibility = LostPanel.Visibility = Visibility.Collapsed;
            Diagram.ViewClock.EndedAt = null;
            Diagram.ViewClock.StateAt = null;
            Title = "Thread::Insight";
            StacksScroll.ScrollToHome();
            ShowPanels();
            ShowThreadsHeader();
        }

        // Parallel stacks as anonymized text (to send when a split looks wrong, without the program's names).
        // One button: all opened, or (any call open) all folded again.
        // The search of the parallel stacks: started with Enter (not with each key: it opens boxes and moves the page);
        // then Enter the next match, Shift+Enter the one before. An emptied box ends it.
        void OnStacksSearchChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            StacksSearchClear.Visibility = StacksSearch.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            StacksSearchNext.IsEnabled = StacksSearchPrevious.IsEnabled = StacksSearch.Text.Trim().Length > 0;
            if (StacksSearch.Text.Trim().Length == 0 && Stacks.Search.Length > 0)
                Stacks.Search = "";
        }

        // The typed text is the search (started now), or it already is: on to the next (by) match.
        void SearchOrStep(int by)
        {
            string typed = StacksSearch.Text.Trim();
            if (typed != Stacks.Search)
                Stacks.Search = typed;
            else
                Stacks.SearchStep(by);
        }

        void OnStacksSearchKey(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                SearchOrStep((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0 ? -1 : 1);
                e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.Escape)
            {
                StacksSearch.Text = "";
                e.Handled = true;
            }
        }

        void OnStacksSearchNext(object sender, RoutedEventArgs e) => SearchOrStep(1);

        void OnStacksSearchClear(object sender, RoutedEventArgs e) => StacksSearch.Text = "";

        void OnStacksSearchPrevious(object sender, RoutedEventArgs e) => SearchOrStep(-1);

        // The process the page shows (or showed last): attached to another, its threads and libraries start anew.
        int _shownPid;

        // The libraries seen so far in this process (a library stays in the list), and the ones unchecked.
        readonly SortedDictionary<string, int> _libraries = new SortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> _hiddenLibraries = new HashSet<string>(StringComparer.Ordinal);
        // Checked by the user: shown although libraries are unchecked by default (all unchecked at first,
        // the program's own code is what one looks for; the checks see them all).
        readonly HashSet<string> _shownLibraries = new HashSet<string>(StringComparer.Ordinal);

        void UpdateLibraries(Core.StoryView story)
        {
            bool changed = false, hid = false;
            foreach (var (name, functions) in Diagram.ParallelStacksView.Libraries(story))
                if (!_libraries.TryGetValue(name, out int known) || known < functions)
                {
                    if (!_libraries.ContainsKey(name) && !_options.StacksAllBoxes && _options.StacksHide == null && !_shownLibraries.Contains(name))
                        hid |= _hiddenLibraries.Add(name);
                    _libraries[name] = functions;
                    changed = true;
                }
            if (hid)
            {
                Stacks.SetHiddenLibraries(_hiddenLibraries);
                ShowStory(story);
            }
            if (changed)
                FillLibraryList();
        }

        // The libraries, then the functions hidden everywhere (the row menu's "hide everywhere"): unchecked, checking one
        // shows it again and takes it off the list (was a line on top of the workspace, "show again" for all).
        // The text size: the whole window scaled (text, boxes, gaps together): the page draws its text in fixed sizes in many
        // places, and only its text larger would not fit its boxes.
        void SetTextScale(double scale)
        {
            ViewerSettings.TextScale = scale;
            RootPanel.LayoutTransform = Math.Abs(scale - 1) < 0.001 ? Transform.Identity : new ScaleTransform(scale, scale);
            FitPanels();
        }

        void OnSettings(object sender, RoutedEventArgs e) => ShowSettings(null);

        // The icon beside the gear. Chosen here, it no longer follows Windows' theme. Started by Visual Studio: for this window
        // only (its theme comes from there at each start), the one chosen for the viewer alone stays.
        void OnSwitchTheme(object sender, RoutedEventArgs e)
        {
            if (_options.Theme == null)
                ViewerSettings.ThemeOfWindows = false;
            SetTheme(!Dark);
        }

        // The theme saved for the viewer opened on its own. Started by Visual Studio, the window has another (Visual Studio's).
        bool _ownDark;

        void ShowSettings(Action<SettingsDialog>? shown)
        {
            var before = new SettingsDialog.Choices
            {
                Theme = ViewerSettings.ThemeOfWindows ? 2 : Dark ? 1 : 0, TextScale = ViewerSettings.TextScale,
                ShowAliases = Stacks.ShowAliases, AnimateAll = Stacks.AnimateAll, HasLibraries = _libraries.Count > 0,
            };
            bool dark = Dark;
            var dialog = new SettingsDialog(before, Apply) { Owner = this };
            if (shown != null)
                dialog.ContentRendered += (s, e) => shown(dialog);
            if (dialog.ShowDialog() != true)
            {
                Apply(before);
                if (_options.Theme != null && Dark != dark) // Visual Studio's theme, not Windows'
                    SetTheme(dark);
                return;
            }

            var result = dialog.Result;
            if (result.Theme != before.Theme && result.Theme != 2)
                _ownDark = result.Theme == 1;
            ViewerSettings.ShowAliases = result.ShowAliases;
            ViewerSettings.AnimateAll = result.AnimateAll;
            if (Stacks.ShowAliases != result.ShowAliases)
                Stacks.ShowAliases = result.ShowAliases;
            if (Stacks.AnimateAll != result.AnimateAll)
                Stacks.AnimateAll = result.AnimateAll;
            if (result.AllLibraries is bool all)
                SetAllLibraries(all);

            void Apply(SettingsDialog.Choices c)
            {
                if (c.Theme != (ViewerSettings.ThemeOfWindows ? 2 : Dark ? 1 : 0))
                {
                    ViewerSettings.ThemeOfWindows = c.Theme == 2;
                    SetTheme(c.Theme == 2 ? WindowsIsDark() : c.Theme == 1);
                }
                if (c.TextScale != ViewerSettings.TextScale)
                    SetTextScale(c.TextScale);
            }
        }

        void FillLibraryList()
        {
            LibraryList.Children.Clear();
            foreach (var kv in _libraries)
            {
                var box = new System.Windows.Controls.CheckBox
                {
                    Content = new System.Windows.Controls.TextBlock { Text = $"{kv.Key}  ({kv.Value})" }, IsChecked = !_hiddenLibraries.Contains(kv.Key), Tag = kv.Key, Margin = new Thickness(0, 1, 0, 1),
                    ToolTip = $"{kv.Value} function{(kv.Value == 1 ? "" : "s")} of {kv.Key} called so far",
                };
                box.SetResourceReference(ForegroundProperty, "Lv.Text");
                box.Click += OnLibraryClick;
                LibraryList.Children.Add(box);
            }
            void Hidden(string header, List<(string Name, string ToolTip, Action Show)> list)
            {
                if (list.Count == 0)
                    return;
                var title = new System.Windows.Controls.TextBlock { Text = header, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 2) };
                title.SetResourceReference(ForegroundProperty, "Lv.Muted");
                LibraryList.Children.Add(title);
                foreach (var (name, toolTip, show) in list.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var box = new System.Windows.Controls.CheckBox
                    {
                        Content = new System.Windows.Controls.TextBlock { Text = Diagram.ParallelStacksView.ShortName(name) }, IsChecked = false, Margin = new Thickness(0, 1, 0, 1), ToolTip = toolTip,
                    };
                    box.SetResourceReference(ForegroundProperty, "Lv.Text");
                    box.Click += (s, e) => show();
                    LibraryList.Children.Add(box);
                }
            }
            Hidden("Hidden classes", Stacks.HiddenClasses.Select(c => (FunctionInfo.ClassName(c), $"{FunctionInfo.ClassAndPath(c)}: hidden everywhere (all its methods and what they call). Checked: shown again", (Action)(() => Stacks.ShowClass(c)))).ToList());
            Hidden("Hidden functions", Stacks.HiddenFunctions.Select(f => (f.Name, $"{f.Name}: hidden everywhere (its rows and what it calls). Checked: shown again", (Action)(() => Stacks.ShowFunction(f.Identity)))).ToList());
            LibrariesHeader.Text = $"Libraries ({_libraries.Count})" + (Stacks.HiddenCount > 0 ? $"  ·  {Stacks.HiddenCount} hidden" : "");
        }

        void OnLibraryClick(object sender, RoutedEventArgs e)
        {
            var box = (System.Windows.Controls.CheckBox)sender;
            if (box.IsChecked == true)
            {
                _hiddenLibraries.Remove((string)box.Tag);
                _shownLibraries.Add((string)box.Tag);
            }
            else
            {
                _hiddenLibraries.Add((string)box.Tag);
                _shownLibraries.Remove((string)box.Tag);
            }
            Stacks.SetHiddenLibraries(_hiddenLibraries);
            if (_last != null)
                ShowStory(_last.Story);
        }

        // The wait cursor now (Windows shows it at once, before the click's work blocks this thread), back to normal after
        // the next render: the work of a click runs before the render, the next update of the page after it (Background).
        void ShowBusy()
        {
            if (System.Windows.Input.Mouse.OverrideCursor != null)
                return;
            System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                new Action(() => System.Windows.Input.Mouse.OverrideCursor = null));
        }

        void OnStacksExpandAll(object sender, RoutedEventArgs e) => Stacks.ExpandAllIn();

        void OnStacksCollapseAll(object sender, RoutedEventArgs e) => Stacks.CollapseAllIn();

        void OnStacksSaveAnonymized(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.SaveFileDialog { FileName = "parallel-stacks-anonymized.txt", Filter = "Text|*.txt" };
            if (dialog.ShowDialog(this) != true)
                return;
            // Whether the program still ran (the page then shows its last moment, frozen): said in the text.
            string text = Stacks.DescribeAnonymizedExpanded();
            if (_session?.Exit is ProcessExit exit)
            {
                int line = text.IndexOf('\n') + 1;
                text = text.Insert(line, $"process ended at {exit.Time:HH:mm:ss}, exit code {exit.CodeText}: the page shows its last moment{Environment.NewLine}");
            }
            try
            {
                File.WriteAllText(dialog.FileName, text, new System.Text.UTF8Encoding(true));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                InfoDialog.Show(this, "Save anonymized", $"{Path.GetFileName(dialog.FileName)} could not be saved.\n\n{ex.Message}", warning: true);
                return;
            }
            StatusText.Text = "Saved " + dialog.FileName;
        }

        void OnWaitChanged(object sender, RoutedEventArgs e)
        {
            if (WaitBox.IsChecked != true)
                StopWaiting();
            else if (_session is { Exit: null })
                SetStatus($"Auto attach is on: once {_attachedName} has ended, the next program that starts is attached to.");
            else
                StartWaiting();
        }

        // Auto attach stays on when it has attached (it went off each time): it waits again once no program is attached, for one
        // that starts from then on. A program that runs is never left for another one.
        void WaitAgain()
        {
            if (WaitBox.IsChecked == true && _session is not { Exit: null })
                StartWaiting();
        }

        // While waiting: a program that starts now records from its first call (its start is in).
        ProgramWait? _wait;
        // The program attached to (its file) and the other programs there then. Waiting after its end: one of that file started
        // again before the end was seen is new too (ProgramWait), and with --follow only that file is taken.
        string? _followPath;
        List<int>? _followKnown;

        // The VS extension starts a program: that is the next one, also when another one is shown, was detached, or its end is
        // waited after (only the same file was taken then: another project started with the viewer open was not attached to). What is shown stays until the new one is there.
        void ListenForNextProgram()
        {
            var next = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset,
                SharedBlock.NextProgramEvent(System.Diagnostics.Process.GetCurrentProcess().Id));
            var listener = new System.Threading.Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        next.WaitOne();
                        Dispatcher.Invoke(() =>
                        {
                            WaitAnew(); // before the box: its change starts no other wait
                            WaitBox.IsChecked = true;
                        });
                        next.Reset(); // waiting now: the program can start
                    }
                }
                catch (System.Threading.Tasks.TaskCanceledException)
                {
                    // the window is closing
                }
            }) { IsBackground = true, Name = "Next program" };
            listener.Start();
        }

        void StopWaiting()
        {
            _waitTimer.Stop();
            _wait?.Dispose();
            _wait = null;
            ForgetStarted();
            ShowState();
        }

        // For any program that starts from now on, whatever was waited for before.
        void WaitAnew()
        {
            _wait?.Dispose();
            _wait = null;
            ForgetStarted();
            StartWaiting();
        }

        // The program started here (File > Start program), until it, or a program it starts, is attached to: its hooks may come
        // late (a DLL it loads later) or never.
        (System.Diagnostics.Process Process, string Name, DateTime Since)? _started;
        DateTime? _startedEnded;
        string? _startedNote; // what is wrong so far

        void ForgetStarted()
        {
            if (_started != null && ProcessBox.ItemsSource is IEnumerable<ProcessItem> items && items.Any(i => i.Waiting))
            {
                bool shown = ProcessBox.SelectedItem is ProcessItem { Waiting: true };
                ProcessBox.ItemsSource = items = items.Where(i => !i.Waiting).ToList();
                if (shown)
                    ProcessBox.SelectedItem = items.FirstOrDefault();
            }
            _started?.Process.Dispose();
            _started = null;
            _startedEnded = null;
            _startedNote = null;
        }

        void OnStartProgram(object sender, RoutedEventArgs e)
        {
            var dialog = new StartProgramDialog(ViewerSettings.Programs) { Owner = this };
            if (dialog.ShowDialog() == true)
                StartProgram(dialog.Program);
        }

        // What is shown stays until the new program is there, as with the extension's start. The viewer waits before the program
        // starts: its hooks look for a waiting viewer at the first call.
        void StartProgram(ProgramStart program)
        {
            WaitAnew();
            string name = Path.GetFileName(program.File);
            System.Diagnostics.Process process;
            try
            {
                process = program.Start();
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException || e is IOException)
            {
                StopWaiting();
                WaitAgain();
                string why = e is System.ComponentModel.Win32Exception { NativeErrorCode: 740 } // ERROR_ELEVATION_REQUIRED
                    ? "It asks for administrator rights: start the viewer as administrator, then start the program from it." : e.Message;
                Tell($"{name} could not be started.", why);
                return;
            }
            if (_options.TestSteps == null)
                program.Remember(ViewerSettings.Programs);
            _started = (process, name, DateTime.UtcNow);
            RefreshProcesses();
            SetStatus($"Started {name} (pid {process.Id}): attached to at its first call of code with Thread::Insight.");
        }

        // Nothing to attach to so far: said, instead of waiting without a word. A program that runs on is still waited for.
        void CheckStarted()
        {
            if (_started is not var (process, name, since) || _wait == null)
                return;
            const string build = "Enable Thread::Insight for the program, or for a DLL it loads (in Visual Studio: right-click the project), build it (x64 Debug), then start it again.";
            if (process.HasExited)
            {
                _startedEnded ??= DateTime.UtcNow;
                if ((DateTime.UtcNow - _startedEnded.Value).TotalSeconds < 2) // it may have started another program
                    return;
                string ended = $"{name} ended (exit code {ProcessWatch.Describe(unchecked((uint)process.ExitCode))}) and ran no code with Thread::Insight.";
                StopWaiting();
                WaitAgain();
                Tell(ended, build);
                return;
            }
            if (_startedNote != null)
                return;
            if ((SharedBlock.Problem(process.Id) ?? (SharedBlock.Is32Bit(process.Id) ? SharedBlock.Only64Bit : null)) is string problem)
                _startedNote = $"{name} {problem}.";
            else if ((DateTime.UtcNow - since).TotalSeconds >= 5)
                _startedNote = $"{name} runs, but no code with Thread::Insight has run in it so far. The viewer goes on waiting: a DLL may be loaded later.";
            else
                return;
            RefreshProcesses(); // its warning sign
            SetStatus(_startedNote);
        }

        void Tell(string what, string more)
        {
            SetStatus(what);
            if (_options.TestSteps == null)
                InfoDialog.Show(this, "Start program", what + "\n\n" + more, warning: true);
        }

        void StartWaiting(bool follow = false)
        {
            // (Waiting already: the programs started since then are still the next ones.)
            _wait ??= !follow || _followKnown == null ? new ProgramWait()
                : _options.Follow ? new ProgramWait(_followKnown, _followPath)
                : new ProgramWait(ProgramWait.Programs().Where(p => p == _shownPid || _followKnown.Contains(p) || _followPath == null
                    || !string.Equals(SharedBlock.ImagePath(p), _followPath, StringComparison.OrdinalIgnoreCase)));
            StatusText.Text = "Waiting for a new process with Thread::Insight…";
            _waitTimer.Start();
            ShowState();
        }

        void CheckForNewProcess()
        {
            if (_wait == null)
                return;
            int pid;
            ProgramClaim? claim;
            try
            {
                if (!_wait.Look(out pid, out claim))
                    return;
            }
            catch
            {
                // The waiting is over then: said so, not only in the error's dialog (the box stayed ticked, and nothing waited
                // any more: the timer does not go on after an exception).
                WaitBox.IsChecked = false;
                StopWaiting(); // (its ShowState: with the box unticked)
                StatusText.Text = "Not waiting for a new process any more: an error.";
                throw;
            }
            using (claim) // the session's once it has started
            {
                StopWaiting();
                RefreshProcesses();
                Attach(pid, claim: claim);
            }
        }

        void Attach(int pid, bool reset = false, ProgramClaim? claim = null)
        {
            Detach();
            StopWaiting(); // for the next one: again once this one is gone
            CloseReplay();
            _startJumpDone = false;
            // Another process: its threads and libraries only (the ones before were shown as ended); the same one again
            // (attached anew): its ended threads stay.
            bool newProgram = pid != _shownPid;
            string? exeBefore = _shownPid != 0 ? _attachedName : null; // the program shown before (null: none)
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                _attachedName = process.ProcessName;
            }
            catch (Exception e) when (e is ArgumentException || e is InvalidOperationException) // ended
            {
                _attachedName = "process";
            }
            // Recording from the start: from the attach's first update (attached to a new process: its start).
            string? recordTo = _options.RecordFile ?? (RecordFromStart.IsChecked == true ? NewRecordingPath(_attachedName) : null);
            var session = LiveSession.TryStart(pid, out string? problem, recordTo, reset, claim);
            if (session == null)
            {
                claim?.LetGoOn(); // a program that waits at its start for this viewer: not stopped while the message is open
                SetStatus($"Can't attach to process {pid}: {problem}.");
                if (_options.SnapshotFile == null)
                    InfoDialog.Show(this, "Thread::Insight", $"Can't attach to process {pid}:\n\n{problem}.", warning: true);
                WaitAgain();
                return; // the page before stays, as of its time (its lists too: cleared only once attached)
            }
            _shownPid = pid;
            // The page before's snapshot is not this program's (a theme switch rebuilt the lists from it);
            // frozen before: the new program shown as it comes.
            _last = null;
            _frozenLatest = null;
            FreezeButton.IsChecked = false;
            Stacks.Clear(newProgram);
            if (reset || newProgram)
                _initExit?.Close(); // the program before's, or what a reset dropped (its module, phase and folds)
            // Another program (not this one started again): the search was for the one before's functions.
            if (exeBefore != null && !string.Equals(exeBefore, _attachedName, StringComparison.OrdinalIgnoreCase))
                StacksSearch.Text = "";
            if (newProgram && _libraries.Count > 0)
            {
                _libraries.Clear(); // what was hidden or shown by name stays (_hiddenLibraries, _shownLibraries)
                FillLibraryList();
            }
            _pageSession = null;
            ExitBanner.Visibility = Visibility.Collapsed;
            OverloadBanner.Visibility = Visibility.Collapsed;
            PlainExeBanner.Visibility = Visibility.Collapsed;
            Diagram.ViewClock.EndedAt = null;
            Diagram.ViewClock.StateAt = null;
            LostPanel.Visibility = Visibility.Collapsed; // the program before's
            _gaps = default;
            session.RecordEvents = true;
            session.ExtraRecordDepth = _options.RecordDeeper;
            _splitThreads.Clear(); // thread ids: of the program before
            session.SplitThreads = Array.Empty<uint>();
            session.SnapshotReady += s => Offer(session, s);
            RecordButton.IsEnabled = true;
            RecordButton.IsChecked = false;
            RecordButton.IsChecked = recordTo != null;
            session.Failed += ex => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_session == null || _session == session) // not over another program's page
                    SetStatus("Error: " + ex.Message);
            }));
            _session = session;
            Stacks.Live = true;
            Stacks.ProgramEnded = false;
            ApplyShownKinds();
            ShowAttached();
            ShowTitle(pid);
            _followPath = SharedBlock.ImagePath(pid);
            LookAtExe(session, _followPath);
            _followKnown = ProgramWait.Programs().Where(p => p != pid).ToList();
            if (recordTo != null)
                Dispatcher.BeginInvoke(new Action(() => StatusText.Text = "Recording from the start to " + recordTo), System.Windows.Threading.DispatcherPriority.Background);
            RefreshProcesses(); // the list shows the process attached to (not the first one listed)
        }

        // The .exe itself is not built with Thread::Insight (its project was not enabled, as one that was not loaded): said, else its
        // functions are missing without a word. In the background: large files.
        async void LookAtExe(LiveSession session, string? exe)
        {
            if (exe == null || _plainExeClosed.Contains(exe) || await System.Threading.Tasks.Task.Run(() => OwnCode.HasThreadInsight(exe)) != false || _session != session)
                return;
            string name = Path.GetFileName(exe);
            PlainExeText.Text = $"{name} itself is built without Thread::Insight, so its own functions are missing here. To see them: in Visual Studio, right-click its project, " +
                "choose Enable Thread::Insight, then start it again.";
            PlainExeBanner.Visibility = Visibility.Visible;
        }
        readonly HashSet<string> _plainExeClosed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void OnPlainExeClosed(object sender, RoutedEventArgs e)
        {
            if (_followPath != null)
                _plainExeClosed.Add(_followPath);
            PlainExeBanner.Visibility = Visibility.Collapsed;
        }

        // "Thread::Insight - app (1234)": the program as in the process list.
        void ShowTitle(int pid, string state = "") => Title = $"Thread::Insight - {_attachedName} ({pid}){state}";

        void Detach()
        {
            Stacks.Live = false;
            OverloadBanner.Visibility = Visibility.Collapsed; // not the next session's (or a replay's) news
            if (_session is { Exit: null } s)
            {
                // Its page stays, as of now (its waits' times went on), also when the next attach fails.
                ShowTitle(s.Pid, ", detached");
                Diagram.ViewClock.EndedAt ??= DateTime.Now;
            }
            _session?.End(); // in the background: an update that runs is finished first (the window stood for up to 7 s)
            _session = null;
            RecordButton.IsChecked = false;
            RecordButton.IsEnabled = false;
            ShowAttached();
        }

        // The latest update, not drawn yet. Only the latest is drawn, below input in priority: each
        // update was a job of its own for the UI thread, and when drawing a page took longer than an
        // update (a large program), they piled up and the window did not answer any more.
        readonly object _pendingLock = new object();
        (LiveSession Session, ModelSnapshot Snapshot)? _pending;
        // Its calls' nodes by kind and path (made here, on the update's thread), for the numbers between pages.
        Dictionary<(string Kind, string Key), Core.CallTreeNode>? _pendingNodes;
        ModelSnapshot? _numbersShown; // the update whose numbers are on the page (a page or ShowNumbers)
        LiveSession? _pageSession;    // the session the page's rows are of: another one's numbers wait for its first page
        bool _numbersScheduled;

        void Offer(LiveSession session, ModelSnapshot snapshot)
        {
            var nodes = Diagram.ParallelStacksView.NodesByKey(snapshot.Story);
            bool newKinds = NewKinds(session, snapshot);
            bool schedule, numbers = false;
            lock (_pendingLock)
            {
                // The page with a box the user asked for: at once, not after a page waiting for its time (Asked). One with a new
                // kind of thread: not after the mouse.
                schedule = _pending == null || Asked(snapshot) || newKinds;
                _pending = (session, snapshot);
                _pendingNodes = nodes;
                // A page waits (its time not come): the numbers now (step c of the responsive page).
                if (!schedule && !_numbersScheduled)
                    numbers = _numbersScheduled = true;
            }
            if (schedule)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ShowPending));
            else if (numbers)
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ShowPendingNumbers));
        }

        // The pending update's numbers on the page as it is (the page itself waits for its time): its rows' counts and
        // times, the status line. Not while frozen, nor in a replay.
        void ShowPendingNumbers()
        {
            (LiveSession Session, ModelSnapshot Snapshot)? next;
            Dictionary<(string Kind, string Key), Core.CallTreeNode>? nodes;
            lock (_pendingLock)
            {
                _numbersScheduled = false;
                next = _pending;
                nodes = _pendingNodes;
            }
            if (next is not var (session, snapshot) || nodes == null || session != _session || session != _pageSession || _replay != null ||
                FreezeButton.IsChecked == true || ReferenceEquals(snapshot, _numbersShown))
                return;
            if (DateTime.UtcNow < _scrolledUntil)
            {
                // Scrolled: ShowPending has been called for this update, or will be, and its timer brings the numbers when the
                // page rests. (Not called from here: in the pause's last millisecond the two called each other until the
                // pause was over or the stack full, and the window was gone without a word.)
                return;
            }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _numbersShown = snapshot;
            _last = snapshot; // what the controls rebuild the page from (a library hidden, the theme): not the older page's
            ShowStatus(session, snapshot);
            Stacks.ShowNumbers(snapshot.Story, nodes);
            _uiStats?.NumbersShown(snapshot, clock.Elapsed.TotalMilliseconds, snapshot.StateAt);
        }

        // The views are rebuilt from an update at most as often as leaves the window three quarters of
        // its time (and four times a second at most): a page that takes 80 ms to build and draw, rebuilt
        // with every update (six a second), kept the window busy; clicks and scrolling lagged.
        DateTime _nextShow = DateTime.MinValue;
        readonly UiStats? _uiStats; // how responsive the window is (file.ui.txt with a snapshot; else null)
        System.Windows.Threading.DispatcherTimer? _showLater;

        // While the page is scrolled (wheel, scroll bar, keys), no update: building and drawing a large page
        // (MariaDB, all open: 300 ms) stopped the scrolling once a second. The update comes when it rests.
        DateTime _scrolledUntil = DateTime.MinValue;
        const double ScrollRestMs = 500;
        // A new page (built and laid out on this thread: seconds for a large one) only when the mouse has rested on the page
        // that long; the numbers go on between (ScrollRestMs). Held at most PageHoldFactor times what the last page took (one of
        // some ms: not noticeably; seconds: 20 s): held for 20 s whatever it took, a small program's threads came that late
        // while the mouse moved. A page with a new kind of thread waits for no mouse (NewKinds).
        DateTime _inputUntil = DateTime.MinValue, _pageShownAt = DateTime.UtcNow;
        const double PageRestMs = 1500, PageHoldMostMs = 20_000, PageHoldFactor = 20;
        double _pageMs; // what the last page took

        // The page's session and its kinds of threads (read on the updates' thread too).
        volatile Tuple<LiveSession, HashSet<string>>? _pageKinds;

        bool NewKinds(LiveSession session, ModelSnapshot snapshot) =>
            !(_pageKinds is { } page && page.Item1 == session) || snapshot.Story.CallTrees.Any(t => !page.Item2.Contains(t.Thread));

        void NoteInput() => _inputUntil = DateTime.UtcNow.AddMilliseconds(PageRestMs);

        void OnStacksScrolled(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
        {
            if (e.VerticalChange != 0 || e.HorizontalChange != 0)
                HoldWhileScrolling();
        }

        // Scrolled (the page, or a box's rows): no page and no analysis until it rests.
        void HoldWhileScrolling()
        {
            _scrolledUntil = DateTime.UtcNow.AddMilliseconds(ScrollRestMs);
            NoteInput();
            // The analysis waits too: its garbage made .NET stop the window for collections while scrolling.
            if (_session != null)
                System.Threading.Interlocked.Exchange(ref _session.HoldUntilTicks, _scrolledUntil.Ticks);
        }

        // For tests: the page scrolled a wheel step (48 px) per frame shown, the time between frames.
        string FrameSweep(string name)
        {
            StacksScroll.ScrollToVerticalOffset(0);
            StacksScroll.UpdateLayout();
            var gaps = new List<double>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan lastFrame = TimeSpan.Zero;
            double last = -1, y = 0;
            var frame = new DispatcherFrame();
            EventHandler? tick = null;
            tick = (s, e) =>
            {
                var at = ((RenderingEventArgs)e).RenderingTime;
                if (at == lastFrame)
                    return; // the same frame
                lastFrame = at;
                double now = clock.Elapsed.TotalMilliseconds;
                if (last >= 0)
                    gaps.Add(now - last);
                last = now;
                y += 48;
                if (y > StacksScroll.ScrollableHeight || gaps.Count >= 150)
                {
                    CompositionTarget.Rendering -= tick;
                    frame.Continue = false;
                    return;
                }
                StacksScroll.ScrollToVerticalOffset(y);
            };
            int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
            double hoverMs = Stacks.HoverMs, hoverDrawMs = Stacks.HoverDrawMs;
            long hovers = Stacks.Hovers, renders = Stacks.Renders;
            var busy = System.Diagnostics.Stopwatch.StartNew();
            double uiMs = 0; // the UI thread's jobs during the sweep (not waiting for a frame)
            DispatcherHookEventHandler started = (s, e) => busy.Restart();
            DispatcherHookEventHandler completed = (s, e) => uiMs += busy.Elapsed.TotalMilliseconds;
            Dispatcher.Hooks.OperationStarted += started;
            Dispatcher.Hooks.OperationCompleted += completed;
            CompositionTarget.Rendering += tick;
            Dispatcher.PushFrame(frame);
            Dispatcher.Hooks.OperationStarted -= started;
            Dispatcher.Hooks.OperationCompleted -= completed;
            string ui = $", UI jobs {uiMs:0} ms, hover {Stacks.Hovers - hovers} times {Stacks.HoverMs - hoverMs:0} ms (its layer drawn {Stacks.HoverDrawMs - hoverDrawMs:0} ms), page draws {Stacks.Renders - renders}";
            string gcs = $", collections gen0 {GC.CollectionCount(0) - gc0} gen1 {GC.CollectionCount(1) - gc1} gen2 {GC.CollectionCount(2) - gc2}, heap {GC.GetTotalMemory(false) / 1e9:0.00} GB";
            if (gaps.Count == 0)
                return name + ": no frames";
            var sorted = gaps.OrderBy(g => g).ToList();
            return $"{name}: {gaps.Count} frames, {gaps.Average():0.0} ms apart (median {sorted[sorted.Count / 2]:0.0}, 90 % {sorted[sorted.Count * 9 / 10]:0.0}, longest {sorted[sorted.Count - 1]:0.0} ms) = {1000 / gaps.Average():0} frames/s" + gcs + ui;
        }

        // A thread moved to its own box or back (its box's threads menu, its own box's ×): the list the session was given.
        // The page that shows it waits for nothing: it waited for the mouse to rest 1.5 s on the page (PageRestMs), and
        // after a click on the page it moves on: an own box's × took seconds, a box's × none.
        volatile IReadOnlyCollection<uint>? _splitAsked;

        bool Asked(ModelSnapshot snapshot) => _splitAsked is { } asked && ReferenceEquals(snapshot.SplitThreads, asked);

        void ShowPending()
        {
            bool asked, newKinds;
            lock (_pendingLock)
            {
                asked = _pending is var (_, waiting) && Asked(waiting);
                newKinds = _pending is var (of, update) && NewKinds(of, update);
            }
            if (asked)
            {
                _splitAsked = null;
                _showLater?.Stop();
                _nextShow = DateTime.MinValue;
                _inputUntil = DateTime.MinValue;
                _scrolledUntil = DateTime.MinValue;
            }
            double scrolling = (_scrolledUntil - DateTime.UtcNow).TotalMilliseconds;
            double held = Math.Min(PageHoldMostMs, PageHoldFactor * _pageMs) - (DateTime.UtcNow - _pageShownAt).TotalMilliseconds; // at most, from now
            double resting = newKinds ? 0 : Math.Min(held, (_inputUntil - DateTime.UtcNow).TotalMilliseconds);
            double wait = Math.Max(Math.Max(scrolling, resting), (_nextShow - DateTime.UtcNow).TotalMilliseconds);
            if (wait > 1)
            {
                // The numbers not while the page is scrolled either (a redraw of all boxes for each update stopped the
                // scrolling every second or two): looked at again when it rests.
                if (scrolling <= 1)
                    ShowPendingNumbers();
                // Too early: later, with the update that is the latest then (it stays pending).
                _showLater ??= new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background);
                _showLater.Stop();
                _showLater.Interval = TimeSpan.FromMilliseconds(wait);
                _showLater.Tick -= OnShowLater;
                _showLater.Tick += OnShowLater;
                _showLater.Start();
                return;
            }
            (LiveSession Session, ModelSnapshot Snapshot)? next;
            lock (_pendingLock)
            {
                next = _pending;
                _pending = null;
                _pendingNodes = null;
            }
            if (next is var (session, snapshot))
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                Show(session, snapshot);
                _pageShownAt = DateTime.UtcNow;
                double ms = _pageMs = clock.Elapsed.TotalMilliseconds + Stacks.LastDrawMs;
                _nextShow = DateTime.UtcNow.AddMilliseconds(snapshot.ProcessExited ? 0 : Math.Max(250, 3 * ms));
            }
        }

        void OnShowLater(object? sender, EventArgs e)
        {
            _showLater?.Stop();
            ShowPending();
        }

        (LiveSession Session, ModelSnapshot Snapshot)? _frozenLatest; // the latest update while Freeze is on

        void Show(LiveSession from, ModelSnapshot snapshot)
        {
            if (from != _session)
                return;
            if (FreezeButton.IsChecked == true)
            {
                // Kept for the unfreeze: the program may end meanwhile, and no update comes after the
                // last one (its end state and banner were lost).
                _frozenLatest = (from, snapshot);
                return;
            }
            _frozenLatest = null;
            var pageClock = System.Diagnostics.Stopwatch.StartNew(); // only a page built (not frozen, not an old session's)
            bool firstPage = _last == null;
            _last = snapshot;
            if (firstPage)
                ShowState(); // the welcome panel goes
            _numbersShown = snapshot;
            _pageSession = from;
            _pageKinds = Tuple.Create(from, new HashSet<string>(snapshot.Story.CallTrees.Select(t => t.Thread), StringComparer.Ordinal));
            if (snapshot.ProcessExited && from.Exit != null)
                ShowExit(from.Pid, from.Exit); // before the views: they show the state at the end
            UpdateTree(from.RecordingAvailable, snapshot.Story);
            ShowStatus(from, snapshot);
            _uiStats?.PageShown(snapshot, pageClock.Elapsed.TotalMilliseconds, snapshot.StateAt, snapshot.HandedAt);
        }

        void ShowStatus(LiveSession from, ModelSnapshot snapshot)
        {
            // The threads are on the right ("4 threads in 4 places"); the program's numbers here.
            // Calls the runtime could not count (a thread's pair table full, or no memory for more of it): not events lost.
            // Only when there are any ("dropped 0" always; "dropped 9,361,182" read as lost events, Godot).
            // The calls/s in a fixed width (figure spaces, as wide as a digit): the text after it moved with each digit more or less.
            string rate = snapshot.TotalRate.ToString("N0", CultureInfo.CurrentCulture).PadLeft(11, '\u2007');
            // Short: what it means in the bar's tooltip (its notes); exited: the state badge says it.
            var notes = new List<string>();
            // Ended: the last rate seen, not one now.
            string line = from.Exit is { } end
                ? string.Format(CultureInfo.CurrentCulture, "{0} (pid {1})  ·  ended {2:HH:mm:ss}, exit code {3}  ·  last rate {4:N0} calls/s", _attachedName, from.Pid, end.Time, end.CodeText, snapshot.TotalRate)
                : string.Format(CultureInfo.CurrentCulture, "{0} (pid {1})  ·  {2} calls/s", _attachedName, from.Pid, rate);
            void Note(string shortText, string meaning)
            {
                line += "  ·  " + shortText;
                notes.Add(shortText + ": " + meaning);
            }
            // Calls not counted, threads not seen and late signals: in the gaps warning (ShowGaps), not here.
            if (snapshot.Story.BehindMs > 0)
                Note($"{snapshot.Story.BehindMs / 1000:N1} s behind", $"{snapshot.Story.EventsWaiting:N0} events wait to be analysed");
            if (from.Recording is var (_, _, events, bytes))
                Note($"● recording {bytes / 1e6:N1} MB", $"{events:N0} events");
            _statusOwn = line;
            _statusNotes = notes;
            _statusMore = null;
            StatusText.Text = line;
            ShowGaps(snapshot);
            ShowSelection(); // its row may be folded away, or back
            ShowOverload(from, snapshot);
            if (StatusBar.ToolTip is Controls.ToolTip { IsOpen: true } tip)
                tip.Content = StatusNumbers(); // open: kept up to date
            Stacks.NotSeenThreads = snapshot.OverflowThreads;
            Stacks.NotCountedCalls = snapshot.Dropped;
            Stacks.QuietThreads = snapshot.QuietThreads;
        }

        // The viewer can't keep up (its queue full, the page far behind, or its updates come seldom): the user is told to reduce the program's load. Not
        // after the program ended (what waits is all there is; the page catches up).
        void ShowOverload(LiveSession from, ModelSnapshot snapshot)
        {
            var d = from.Numbers();
            d.BehindMs = snapshot.Story.BehindMs; // the page's own lag (with its analysis), not the queue's now
            d.CallsPerSecond = snapshot.TotalRate;
            bool show = !snapshot.ProcessExited && d.Overloaded(OverloadBanner.Visibility == Visibility.Visible);
            if (show)
                OverloadText.Text = d.OverloadText();
            OverloadBanner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

        // The status bar's tooltip: the events' way from the program's rings through the viewer's queue to the page, the
        // runtime's limits, the viewer's memory. A table: a name, its number, what it means.
        List<string> _statusNotes = new List<string>(); // what the live line's short items mean (ShowStatus)

        UIElement StatusNumbers()
        {
            var grid = new Controls.Grid { Margin = new Thickness(2) };
            grid.ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new Controls.ColumnDefinition { Width = GridLength.Auto });
            void Add(UIElement e, int column, int span = 1)
            {
                Controls.Grid.SetRow(e, grid.RowDefinitions.Count - 1);
                Controls.Grid.SetColumn(e, column);
                Controls.Grid.SetColumnSpan(e, span);
                grid.Children.Add(e);
            }
            void Section(string title)
            {
                grid.RowDefinitions.Add(new Controls.RowDefinition());
                Add(new Controls.TextBlock { Text = title, FontWeight = FontWeights.Bold, Margin = new Thickness(0, grid.RowDefinitions.Count > 1 ? 8 : 0, 0, 2) }, 0, 3);
            }
            void Row(string name, string value, string note = "", bool bad = false)
            {
                grid.RowDefinitions.Add(new Controls.RowDefinition());
                Add(new Controls.TextBlock { Text = name, Margin = new Thickness(8, 0, 16, 0) }, 0);
                var number = new Controls.TextBlock { Text = value, TextAlignment = TextAlignment.Right, FontWeight = bad ? FontWeights.Bold : FontWeights.Normal };
                number.SetResourceReference(Controls.TextBlock.ForegroundProperty, bad ? "Lv.BadText" : "Lv.Text"); // (black on the dark theme's tooltip before)
                Add(number, 1);
                Add(new Controls.TextBlock { Text = note, Opacity = 0.7, Margin = new Thickness(12, 0, 0, 0) }, 2);
            }
            string N(double x) => x.ToString("N0", CultureInfo.CurrentCulture);
            string Ms(double ms) => ms < 1000 ? $"{N(ms)} ms" : $"{(ms / 1000).ToString("N1", CultureInfo.CurrentCulture)} s";
            // The message's whole text, the live line's items explained: first (the bar shows them short).
            if (_statusMore != null || _statusNotes.Count > 0)
            {
                Section("Status");
                foreach (var note in (_statusMore != null ? new[] { _statusMore } : Array.Empty<string>()).Concat(_statusNotes))
                {
                    grid.RowDefinitions.Add(new Controls.RowDefinition());
                    Add(new Controls.TextBlock { Text = note, Margin = new Thickness(8, 0, 0, 0), TextWrapping = TextWrapping.Wrap, MaxWidth = 640 }, 0, 3);
                }
            }
            if (_session is not LiveSession session || _last is not ModelSnapshot snapshot)
            {
                Section("Not attached");
                return grid;
            }
            var d = session.Numbers();
            Section($"Events from the program (in {N(d.Seconds)} s; per second: the last 10 s)");
            Row("read from the rings", N(d.Read), $"{N(d.ReadPerSecond)}/s");
            Row("lost in the rings", N(d.RingLost), d.RingLost > 0 ? $"{N(d.RingLostPerSecond)}/s · overwritten before the viewer read them" : "overwritten before the viewer read them", d.RingLost > 0);
            Row("analysed", N(d.Taken), $"{N(d.TakenPerSecond)}/s in {N(d.Takes)} updates");
            Row("waiting in the viewer", N(d.Waiting), $"at most {N(d.MostWaiting)} of room for {N(d.Room)}", d.Waiting > d.Room / 2);
            Row("rings not read: queue full", N(d.NotReadFull), "times; the program's events meanwhile lost in its rings", d.NotReadFull > 0);
            Row("page behind the program", Ms(d.BehindMs), $"at most {Ms(d.MostBehindMs)}", d.BehindMs > 2000);
            Row("oldest event's wait", Ms(d.OldestWaitMs), $"at most {Ms(d.MostOldestWaitMs)} (read to analysed)");
            Row("analysis speed", N(d.EventsPerSecondOfWork), "events per second of the viewer's work");
            Section("In the program (the runtime)");
            Row("all calls", N(snapshot.TotalRate), "per second, library calls too");
            Row("threads with a slot", N(snapshot.SlotsUsed), $"{N(snapshot.ActiveThreads)} running now");
            Row("threads not seen", N(snapshot.OverflowThreads), "no slot was free when they started", snapshot.OverflowThreads > 0);
            Row("calls not counted", N(snapshot.Dropped), "no room in a thread's pair table", snapshot.Dropped > 0);
            Row("lost events (all)", N(snapshot.Story.LostEvents), "the call trees' gaps", snapshot.Story.LostEvents > 0);
            Row("events left out", N(snapshot.Story.UnknownKindEvents), "what their thread does was not known in time", snapshot.Story.UnknownKindEvents > 0);
            Row("read too late", N(snapshot.Story.WakesTooLate), "signals and waits: who woke whom may be wrong there", snapshot.Story.WakesTooLate > 0);
            Section("The viewer");
            Row("garbage collections", $"{N(d.Gen0)} · {N(d.Gen1)} · {N(d.Gen2)}", "gen0 · gen1 · gen2");
            Row("memory", $"{N(d.HeapMb)} MB", $"managed heap; most in use {N(d.PeakWorkingSetMb)} MB");
            return grid;
        }

        // The process ended: what it showed last stays (as of its end); a banner says when and with
        // which exit code, red unless 0.
        void ShowExit(int pid, ProcessExit exit)
        {
            Stacks.Live = false;
            Stacks.ProgramEnded = true;
            Diagram.ViewClock.EndedAt = exit.Time;
            ShowAttached(); // Attach again (another program, or this one's next start)
            // A banner only for a failure (also an unknown exit code); a clean end: the badge and the status bar say it (a green banner that stays is noise).
            string how = $"{_attachedName} (pid {pid}) ended at {exit.Time:HH:mm:ss}, exit code {exit.CodeText}. Shown as it was at its end.";
            bool failed = exit.Failed || exit.Code == null;
            ExitText.Text = how;
            ExitBanner.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
            SetStatus(how);
            ShowTitle(pid, $", ended, exit code {exit.CodeText}");
            // Auto attach, or started by the VS extension: on to the next start (the pages stay until then).
            if (_options.Follow || WaitBox.IsChecked == true)
            {
                StartWaiting(follow: true); // before the box: its change starts no other wait
                WaitBox.IsChecked = true;
                SetStatus($"{_attachedName} (pid {pid}) ended at {exit.Time:HH:mm:ss}, exit code {exit.CodeText}: waiting for the next start.");
            }
            RefreshProcesses(); // its name red
        }

        readonly List<uint> _splitThreads = new List<uint>(); // threads shown in a box of their own

        // The trees the updates bring: all of them (every page shows all thread kinds).
        void ApplyShownKinds()
        {
            if (_session != null)
                _session.ShownKinds = null;
        }

        static IEnumerable<int> Ids(CallTreeNode n) => new[] { n.Id }.Concat(n.Calls.SelectMany(Ids));

        // Library frames that lead to own code (asio's handler chain to Session::onRead) stay in the dump.
        static bool ReachesOwn(CallTreeNode n) => n.Calls.Any(c => !c.IsLibrary && c.Os == OsKind.None || ReachesOwn(c));

        // A call tree in the dump: name, id, depth, count, average, waits, a few levels.
        static void DumpTree(List<string> lines, CallTreeNode n, int indent, int level, HashSet<int> current, int maxLevel)
        {
            if (level > maxLevel || (n.IsLibrary && n.Os == OsKind.None && !n.Waits && level > 0 && !ReachesOwn(n)))
                return; // library internals that do not wait and reach no own code: not worth a line in the dump
            lines.Add($"{new string(' ', indent)}{(current.Contains(n.Id) ? "▶ " : "")}{n.Function}  #{n.Id} d{n.Depth}  x{n.Count}" +
                (double.IsNaN(n.AverageMs) ? "" : $"  {n.AverageMs:N2} ms") +
                (n.Waits ? $"  WAITS{(double.IsNaN(n.WaitShare) ? "" : $" {n.WaitShare:P0}")}" : "") + (n.TimeShare > 0 ? $"  time {n.TimeShare:P1}" : "") + (n.BusyShare > 0 ? $"  busy {n.BusyShare:P2}" : "") +
                (n.Endpoint != null ? $"  [{n.Endpoint}]" : "") + (n.WokenBy != null ? $"  <- {n.WokenBy}" : "") + (n.WaitEnds != null ? $"  ({n.WaitEnds})" : "") +
                (n.Wakes != null ? $"  -> {n.Wakes}" : "") + (n.Muted ? "  muted" : "") + (n.Truncated ? "  truncated" : ""));
            foreach (var c in n.Calls)
                DumpTree(lines, c, indent + 4, level + 1, current, maxLevel);
        }


        Core.StoryView? _summaryStory;

        // "29 threads in 10 places", and the idle boxes folded into chips.
        void UpdateSummary(Core.StoryView? story)
        {
            _summaryStory = story ?? _summaryStory;
            if (_summaryStory == null)
                return;
            int idle = Stacks.IdleFolded;
            StacksSummary.Text = (Stacks.ProgramEnded ? "at the end: " : "") + Diagram.ParallelStacksView.Summary(_summaryStory) // ended: the last snapshot's
                + (idle > 0 ? $"  ·  {idle} idle box{(idle == 1 ? "" : "es")} folded" : "");
        }


        void UpdateTree(bool recordingAvailable, Core.StoryView story)
        {
            if (!recordingAvailable)
                StatusText.Text = "This program can't record call events (built with an older ThreadInsightRuntime.dll?).";
            ShowStory(story);
            UpdateSummary(story);
            JumpAtStart(story.CallTrees);
            UpdateLibraries(story);
            if (_options.HotLog != null)
                LogHottest(story, _options.HotLog);
        }

        // For comparisons with a sampling profiler (--hot-log): at every page the 40 functions with the most own running time
        // (RecentSelfBusy, about the last 10 s) as "time  name  % of a thread  calls/s  ≈", all thread kinds' merged trees.
        static void LogHottest(Core.StoryView story, string file)
        {
            var functions = new Dictionary<string, (string Name, double Self, double Calls, bool Unobserved)>(StringComparer.Ordinal);
            foreach (var tree in story.CallTrees)
            {
                var pending = new Stack<CallTreeNode>();
                pending.Push(tree.Root);
                while (pending.Count > 0)
                {
                    var n = pending.Pop();
                    foreach (var c in n.Calls)
                        pending.Push(c);
                    if (n.NoFunction || n.Function.Length == 0)
                        continue;
                    string key = n.FunctionId != 0 ? n.FunctionId.ToString(CultureInfo.InvariantCulture) : n.Function;
                    functions.TryGetValue(key, out var f);
                    f.Name = n.Function;
                    f.Self += n.RecentSelfBusy;
                    f.Calls += n.RecentCallsPerSecond;
                    f.Unobserved |= n.RecentSelfBusy > 0 && (n.Truncated || n.CallsNotRecorded || n.Calls.Any(c => c.MutedFrame || c.Unrecorded));
                    functions[key] = f;
                }
            }
            var lines = new List<string> { $"== {DateTime.Now:HH:mm:ss.fff}" };
            lines.AddRange(functions.Values.OrderByDescending(f => f.Self).Take(40)
                .Select(f => string.Format(CultureInfo.InvariantCulture, "{0,8:0.00} %  {1,10:0.0}/s  {2}  {3}", f.Self * 100, f.Calls, f.Unobserved ? "≈" : " ", f.Name)));
            File.AppendAllLines(file, lines);
        }

        void ShowStory(Core.StoryView story) => Stacks.Show(story);

        // The first update with threads: a thread kind asked for (--show "kind", --select-thread
        // "kind;n"), else (test pictures) the first stuck or overdue one: its box on the parallel stacks.
        void JumpAtStart(IReadOnlyList<ThreadCallTree> trees)
        {
            if (_startJumpDone || trees.Count == 0)
                return;
            _startJumpDone = true;
            var parts = (_autoSelect ?? "").Split(';');
            _autoSelect = null;
            var kind = parts[0].Length > 0 && parts[0] != "stacks" && parts[0] != "all" ? trees.FirstOrDefault(t => t.Thread.Contains(parts[0]))
                : !Stacks.AutoPick ? null : trees.FirstOrDefault(t => t.Stuck) ?? trees.FirstOrDefault(t => t.Overdue);
            if (kind == null)
                return;
            uint thread = parts.Length > 1 && int.TryParse(parts[1], out int n) && n >= 1 && n <= kind.PerThread.Count ? kind.PerThread[n - 1].ThreadId : 0;
            if (Stacks.JumpToKind(kind.Thread, thread) is string text)
                StatusText.Text = text;
        }

        // ---- Menus

        void OnExit(object sender, RoutedEventArgs e) => Close();

        void OnThreadsCollapseAll(object sender, RoutedEventArgs e) => Overview.CollapseAll();
        void OnThreadsExpandAll(object sender, RoutedEventArgs e) => Overview.ExpandAll();
        void OnThreadsFilter(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            Overview.Filter = ThreadsFilter.Text.Trim();
            ThreadsFilterClear.Visibility = ThreadsFilter.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowThreadsHeader();
        }

        void OnThreadsFilterClear(object sender, RoutedEventArgs e) => ThreadsFilter.Text = "";

        void OnThreadsFilterKey(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Escape && ThreadsFilter.Text.Length > 0)
            {
                ThreadsFilter.Text = "";
                e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.Down) // on into the list, to its lines
            {
                Overview.FocusList();
                e.Handled = true;
            }
        }

        // "Threads (9)", with a filter "Threads (1 of 9)"; none left: said, with a way back.
        void ShowThreadsHeader()
        {
            int all = Stacks.Kinds.Count, shown = Overview.FilterMatches;
            bool filtered = Overview.Filter.Length > 0;
            ThreadsCollapseAll.IsEnabled = Overview.CanCollapseAll;
            ThreadsExpandAll.IsEnabled = Overview.CanExpandAll;
            ThreadsHeader.Text = all == 0 ? "Threads" : filtered ? $"Threads ({shown} of {all})" : $"Threads ({all})";
            ThreadsNoMatch.Visibility = filtered && all > 0 && shown == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        void OnHelpStacks(object sender, RoutedEventArgs e) => GuideDialog.Show(this);

        void OnAbout(object sender, RoutedEventArgs e)
        {
            // The list of the open source parts, then each part's own licence file, unchanged.
            string file = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt"), licences = Path.Combine(AppContext.BaseDirectory, "licenses");
            var texts = new[] { file }.Where(File.Exists).Concat(Directory.Exists(licences) ? Directory.GetFiles(licences, "*.txt").OrderBy(f => f, StringComparer.OrdinalIgnoreCase) : Enumerable.Empty<string>())
                .Select(f => (f == file ? "" : $"---- {Path.GetFileName(f)} ----\n\n") + File.ReadAllText(f).Trim()).ToList();
            InfoDialog.Show(this, "About Thread::Insight",
                $"Thread::Insight {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}\n\nA live call-stack viewer for C++ programs: where all threads are now, what they wait for, who wakes whom.\n\nCopyright (c) 2026 Jochen Baier, MIT License.",
                details: texts.Count > 0 ? string.Join("\n\n\n", texts) : null, link: "https://github.com/JochenBaier/ThreadInsight");
        }

        string DescribeFlows()
        {
            var lines = new List<string> { "flows:" };
            foreach (var f in _last?.Flows ?? Array.Empty<FlowView>())
            {
                lines.Add($"{f.Key}   threads {f.Threads} ({f.ActiveThreads} active)   {f.CallRate:N0} calls/s");
                lines.Add($"    event: {f.EventText ?? "(none)"}   {f.EventRate:N1}/s   {f.EventWaitNs / 1e6:N2} ms per wait");
                lines.Add($"    processing: {string.Join(", ", f.Processing.Select(p => $"{p.Lifeline} ({p.Calls:N0})"))}");
                foreach (var (lifeline, others) in f.SharedWith)
                    lines.Add($"    shared: {lifeline} <-> {string.Join(", ", others)}");
            }
            lines.Add("");
            var story = _last?.Story ?? Core.StoryView.Off;
            if (story.Recording)
            {
                lines.Add("call trees:");
                foreach (var t in story.CallTrees)
                {
                    lines.Add($"  {t.Thread}  threads {t.Threads}" + (t.WaitingIn != null ? $"  now waits in {t.WaitingIn}" : "") +
                        $"  [ns {t.Namespace}, {t.SourceFile ?? "no source"}]  nodes {t.TreeNodes}" + (t.NotShown > 0 ? $"  FULL: {t.NotShown} calls not shown" : "") +
                        $"  ids [{string.Join(" ", t.PerThread.Select(p => p.ThreadId))}]");
                    if (t.SlowCall)
                        lines.Add($"    SLOW: node #{t.LongCall} runs {t.LongCallMs:N0} ms so far, usually {t.SlowUsualMs:N1} ms" + (t.WaitingIn != null ? $", waits in {t.WaitingIn}" : ""));
                    else if (t.Overdue && !t.Stuck)
                        lines.Add($"    OVERDUE: waits in {t.WaitingIn}, usually {t.UsualWaitMs:N1} ms");
                    if (t.Stuck)
                    {
                        lines.Add($"    STUCK{(t.DeadlockText.Length > 0 ? $" ({t.DeadlockText})" : "")}: waits in {t.WaitingIn}, usually {t.UsualWaitMs:N1} ms" +
                            (t.HeldBy != null ? $", lock held by {t.HeldBy} T {t.HeldById}" : ""));
                        foreach (var step in t.Chain)
                            lines.Add($"      -> {step.Thread} {step.Text}");
                    }
                    foreach (var one in t.PerThread.Where(p => p.EntryPath.Length > 0))
                        lines.Add($"    T {one.ThreadId} start: {one.EntryPath}");
                    DumpTree(lines, t.Root, 4, 0, new HashSet<int>(t.Current), _options.DumpLevels);
                }
                // Whether a link's ends are in their thread kinds' trees (the calls list needs them).
                var ids = story.CallTrees.GroupBy(t => t.Thread).ToDictionary(g => g.Key, g => new HashSet<int>(g.SelectMany(t => Ids(t.Root))));
                string Missing(string thread, int node) => ids.TryGetValue(thread, out var set) && set.Contains(node) ? "" : $" [#{node} not in the tree of {thread}{(ids.ContainsKey(thread) ? "" : ": no tree")}]";
                foreach (var l in story.CallTreeLinks)
                    lines.Add($"  link {l.FromThread} #{l.FromNode} -> {l.ToThread} #{l.ToNode}  {l.Label}  x{l.Count}" +
                        Missing(l.FromThread, l.FromNode) + Missing(l.ToThread, l.ToNode));
                // Who started whom (the runtime's thread start table), and where the threads are started.
                var kindOfThread = story.CallTrees.SelectMany(t => t.PerThread.Select(p => (p.ThreadId, t.Thread))).GroupBy(x => x.ThreadId).ToDictionary(g => g.Key, g => g.First().Thread);
                foreach (var s in story.ThreadStarts.OrderBy(s => s.Key))
                    lines.Add($"  thread start: T {s.Key} ({(kindOfThread.TryGetValue(s.Key, out var k1) ? k1 : "?")}) started by T {s.Value.Creator} ({(kindOfThread.TryGetValue(s.Value.Creator, out var k2) ? k2 : "?")}) in {s.Value.Site ?? "?"}");
                void Starts(string kind, CallTreeNode n, string path)
                {
                    path = path.Length == 0 ? n.Function : path + " > " + n.Function;
                    if (n.Os == OsKind.Start)
                        lines.Add($"  CreateThread in {kind}: {path}  x{n.Count}");
                    foreach (var c in n.Calls)
                        Starts(kind, c, path);
                }
                foreach (var t in story.CallTrees)
                    Starts(t.Thread, t.Root, "");
                lines.Add($"  kinds with more than one tree: {string.Join(", ", story.CallTrees.GroupBy(t => t.Thread).Where(g => g.Count() > 1).Select(g => $"{g.Key} ({g.Count()})"))}");
                lines.Add($"  lost events: {story.LostEvents}");
                if (story.WakesTooLate > 0)
                    lines.Add($"  signals and waits read too late to tell who woke whom: {story.WakesTooLate}");
                lines.Add($"  threads without a slot (not seen): {_last?.OverflowThreads ?? 0}");
                if (_session?.Exit is ProcessExit exit)
                    lines.Add($"  process ended at {exit.Time:HH:mm:ss}, exit code {exit.CodeText}");
                lines.Add($"  update: {story.UpdateMs:N0} ms ({story.Timing}), wall clock vs. time stamp counter: {story.ClockErrorMs:N1} ms");
                foreach (var (f, n) in story.TopRecorded)
                    lines.Add($"  recorded: {n,10:N0}  {f}");
                lines.Add("");
            }
            return string.Join(Environment.NewLine, lines) + Environment.NewLine;
        }

        void SaveSnapshot(string file)
        {
            Save((FrameworkElement)Content, file);
            // For tests: what a double click on a function would open (file_source.txt), nothing started.
            if (_options.SourceOf != null && _last != null)
            {
                Core.CallTreeNode? Find(Core.CallTreeNode n) => n.Function.Contains(_options.SourceOf) ? n : n.Calls.Select(Find).FirstOrDefault(x => x != null);
                var node = _last.Story.CallTrees.Where(t => t.HasTree).Select(t => Find(t.Root)).FirstOrDefault(x => x != null);
                Diagram.SourceOpener.DryRun = true;
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(file) ?? "", Path.GetFileNameWithoutExtension(file) + "_source.txt"),
                    node != null ? Diagram.SourceOpener.Open(node) : "not found: " + _options.SourceOf);
            }
            // For tests: the "before/after main" window as a picture too (file_initexit.png).
            if (_options.InitExitPicture && _initExit != null) // the one open (it followed the updates)
            {
                _initExit.UpdateLayout();
                Save((FrameworkElement)_initExit.Content, Path.Combine(Path.GetDirectoryName(file) ?? "", Path.GetFileNameWithoutExtension(file) + "_initexit" + Path.GetExtension(file)));
            }
            else if (_options.InitExitPicture)
            {
                var window = new Diagram.InitExitWindow(Stacks.InitExitCalls, null, Stacks.ProgramEnded && FreezeButton.IsChecked != true) { Owner = this, ShowActivated = false };
                window.Show();
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(file) ?? "", Path.GetFileNameWithoutExtension(file) + "_initexit.txt"), window.TestSources());
                window.UpdateLayout();
                Save((FrameworkElement)window.Content, Path.Combine(Path.GetDirectoryName(file) ?? "", Path.GetFileNameWithoutExtension(file) + "_initexit" + Path.GetExtension(file)));
                window.Close();
            }
            // An endpoints window open: its picture too (file_endpoints.png).
            if (Stacks.EndpointsShown is FrameworkElement endpointsContent)
                Save(endpointsContent, Path.Combine(Path.GetDirectoryName(file) ?? "", Path.GetFileNameWithoutExtension(file) + "_endpoints" + Path.GetExtension(file)));
            // The whole parallel stacks page too, also what is scrolled away: file_page.png.
            if (_options.StacksDump != null) // per snapshot: next to its picture, and the last one in the file named
            {
                File.WriteAllText(_options.StacksDump, Stacks.DescribeAnonymizedExpanded(), new System.Text.UTF8Encoding(true)); // as the Save anonymized button
                File.WriteAllText(Path.ChangeExtension(file, ".stacks.txt"), Stacks.DescribeAnonymized(), new System.Text.UTF8Encoding(true));
            }
            // For tests: the page scrolled through as the wheel does (48 px a notch), the mouse standing in the
            // middle of the view (the page moves under it), each step timed with its draw.
            if (_options.StacksScrollTest)
            {
                StacksScroll.ScrollToVerticalOffset(0);
                StacksScroll.UpdateLayout();
                long draws = Stacks.Renders;
                var all = System.Diagnostics.Stopwatch.StartNew();
                int steps = 0;
                double worst = 0;
                for (double y = 0; y <= StacksScroll.ScrollableHeight && steps < 300; y += 48, steps++)
                {
                    var one = System.Diagnostics.Stopwatch.StartNew();
                    StacksScroll.ScrollToVerticalOffset(y);
                    StacksScroll.UpdateLayout();
                    Stacks.HoverAt(new Point(StacksScroll.HorizontalOffset + StacksScroll.ViewportWidth / 2, y + StacksScroll.ViewportHeight / 2));
                    Dispatcher.Invoke(() => { }, DispatcherPriority.Background); // after its layout and draw
                    worst = Math.Max(worst, one.Elapsed.TotalMilliseconds);
                }
                File.WriteAllText(Path.ChangeExtension(file, ".scroll.txt"),
                    $"{steps} steps of 48 px, page {Stacks.ActualWidth:0} x {Stacks.ActualHeight:0} px: {all.Elapsed.TotalMilliseconds / Math.Max(1, steps):0.0} ms per step (longest {worst:0} ms), " +
                    $"{Stacks.Renders - draws} draws, last draw {Stacks.LastDrawMs:0.0} ms\n");
                // As shown: a wheel step per frame the window shows, the time between the frames (the render
                // thread's work included), with the pulsing on and off.
                File.AppendAllText(Path.ChangeExtension(file, ".scroll.txt"), FrameSweep("pulsing") + Environment.NewLine);
                Stacks.SetPulse(false);
                File.AppendAllText(Path.ChangeExtension(file, ".scroll.txt"), FrameSweep("no pulsing") + Environment.NewLine);
                Stacks.SetPulse(true);
                // Without parts of the drawing: what a frame costs (1 the page's own, 2 the boxes, 4 the layers over them).
                foreach (int skip in new[] { 2, 8, 16, 24 })
                {
                    Stacks.TestSkip = skip;
                    Stacks.InvalidateVisual();
                    Stacks.UpdateLayout();
                    Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                    File.AppendAllText(Path.ChangeExtension(file, ".scroll.txt"), FrameSweep($"without {skip}") + Environment.NewLine);
                }
                Stacks.TestSkip = 0;
                Stacks.InvalidateVisual();
                // The view at the top with the mouse at a point given (or its middle): file_hover.png.
                StacksScroll.ScrollToVerticalOffset(0);
                StacksScroll.UpdateLayout();
                Stacks.HoverAt(_options.StacksHoverAt ?? new Point(StacksScroll.ViewportWidth / 2, StacksScroll.ViewportHeight / 2));
                Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                Save(StacksScroll, Path.Combine(Path.GetDirectoryName(file) ?? "", Path.GetFileNameWithoutExtension(file) + "_hover" + Path.GetExtension(file)));
            }
            if (_options.StacksText != null)
                File.WriteAllText(_options.StacksText, Stacks.Describe(false) + (LostPanel.Visibility == Visibility.Visible
                    ? $"status bar, data not complete: {LostText.Text}{Environment.NewLine}" : ""), new System.Text.UTF8Encoding(true));
            if (_options.StacksAnimate) // for tests: the part of each box's replay in the window (also in the text, for the checks)
            {
                string replay = Stacks.DescribeReplay();
                File.WriteAllText(Path.ChangeExtension(file, ".replay.txt"), replay, new System.Text.UTF8Encoding(true));
                if (_options.StacksText != null)
                    File.AppendAllText(_options.StacksText, replay, new System.Text.UTF8Encoding(false));
            }
            // For tests: the overview's kinds (and whether each is in the workspace) at this snapshot: file.kinds.txt.
            File.WriteAllText(Path.ChangeExtension(file, ".kinds.txt"), string.Join(Environment.NewLine, Stacks.Kinds.Select(k =>
                $"{k.Title}	threads {k.Threads}	{(k.Dead ? "dead" : k.State == 2 ? "stuck" : k.State == 1 ? "waiting" : "running")}	{(Stacks.IsPicked(k.Kind) ? "picked" : "")}	starter {k.Starter ?? "-"}")) + Environment.NewLine);
            if (_options.StacksText != null && PlainExeBanner.Visibility == Visibility.Visible)
                File.AppendAllText(_options.StacksText, "notice: " + PlainExeText.Text + Environment.NewLine, new System.Text.UTF8Encoding(false));
            if (_session != null) // for tests: where the events went
                File.WriteAllText(Path.ChangeExtension(file, ".drain.txt"), _session.DrainStats + Environment.NewLine +
                    (OverloadBanner.Visibility == Visibility.Visible ? "overload notice: " + OverloadText.Text + Environment.NewLine : ""));
            if (_uiStats != null)
                File.WriteAllText(Path.ChangeExtension(file, ".ui.txt"), _uiStats.Describe()); // how responsive the window was
            if (_options.StacksLayout != null)
                File.AppendAllText(_options.StacksLayout, "# " + Path.GetFileName(file) + "\n" + Stacks.DescribeLayout());
            // Not of a page too large for a bitmap (MariaDB with calls open: 9,000 x 30,000 px, out of memory).
            if (Stacks.ActualHeight > 0 && Stacks.ActualWidth * Stacks.ActualHeight < 60e6)
            {
                Stacks.DrawAll = true; // the whole page in the picture, not only the rows near the window
                Stacks.InvalidateVisual();
                Stacks.UpdateLayout();
                Save(Stacks, Path.Combine(Path.GetDirectoryName(file) ?? "", Path.GetFileNameWithoutExtension(file) + "_page" + Path.GetExtension(file)));
                Stacks.DrawAll = false;
                Stacks.InvalidateVisual();
            }
        }

        void Save(FrameworkElement element, string file)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double scale = element.LayoutTransform.Value.M11; // the text size: drawn with it, its size is without
            var bitmap = new RenderTargetBitmap((int)(element.ActualWidth * scale * dpi.DpiScaleX), (int)(element.ActualHeight * scale * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            var under = new DrawingVisual(); // the window's own background is not the element's
            using (var dc = under.RenderOpen())
                dc.DrawRectangle(Diagram.Theme.Brush("Bg"), null, new Rect(0, 0, element.ActualWidth * scale, element.ActualHeight * scale));
            bitmap.Render(under);
            bitmap.Render(element);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(file))
                encoder.Save(stream);
        }
    }
}
