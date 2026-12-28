// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using ThreadInsight.Core;

namespace ThreadInsight.App
{
    /// <summary>
    /// Command line:
    ///   --pid N              attach to process N at start
    ///   --wait               attach to the first process that gets a ThreadInsight block
    ///   --follow             (the VS extension) after the program ends, wait for its next start: the same program file only
    ///   --snapshot file.png  save the window as PNG after --after seconds (default 4), then exit;
    ///                        --after "21;23;25" saves file_1.png, file_2.png, ... at these times
    ///   --show kind             a thread kind's box on the parallel stacks at the start (stacks, all: the first stuck one)
    ///   --stacks-dump file.txt  with --snapshot: the parallel stacks page as anonymized text (also one per snapshot)
    ///   --stacks-text file.txt  with --snapshot: the same with the program's names (the test apps' checks)
    ///   --stacks-animate        parallel stacks: "Animate all boxes" on (with --snapshot: file.replay.txt, the part replayed per box)
    ///   --stacks-scroll Y       parallel stacks: scrolled down to Y (px) for the snapshots
    ///   --stacks-open-all       parallel stacks: all collapsed calls opened
    ///   --stacks-only kind      parallel stacks: pick the first thread of that kind (as a click on its label)
    ///   --dump file.txt      with --snapshot: also write the call trees and links
    ///   --record-deeper N    story: record N levels deeper than usual (as after "record deeper" on a row at the limit)
    /// </summary>
    public partial class App : Application
    {
        // A tooltip stands for at most an hour. WPF's default is int.MaxValue ms, by a timer: its due time is then so far off that
        // it seems to come before a timer that is a little late just then (the ticks are compared as int), and no timer of the
        // window ran any more until the tooltip closed: the viewer did not look for the program, or stood still. Coerced: also
        // where a style or a control sets its own.
        static App() => System.Windows.Controls.ToolTipService.ShowDurationProperty.OverrideMetadata(typeof(DependencyObject),
            new FrameworkPropertyMetadata(LongestToolTip, null, (d, value) => System.Math.Min((int)value, LongestToolTip)));
        const int LongestToolTip = 60 * 60 * 1000;

        protected override void OnStartup(StartupEventArgs e)
        {
            // Above the programs it watches: a program that takes all cores (MariaDB with 50 clients, 10.6 of 12) left the
            // window and its drawing (in software over Remote Desktop) too little time; scrolling stalled.
            try
            {
                System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.AboveNormal;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // not allowed here: as it is
            }
            base.OnStartup(e);
            // A crash leaves its exception and stack in %LOCALAPPDATA%\ThreadInsight\crash.txt.
            // And a dialog with it, to copy (not in a test run: nobody to answer).
            DispatcherUnhandledException += (s, a) =>
            {
                WriteCrash(a.Exception);
                a.Handled = ShowCrash(a.Exception, "in the window", canGoOn: true);
                if (!a.Handled)
                    Shutdown(1);
            };
            System.AppDomain.CurrentDomain.UnhandledException += (s, a) =>
            {
                WriteCrash(a.ExceptionObject as System.Exception);
                // Another thread's: the process ends anyway; the dialog on the window's thread, while it can.
                try
                {
                    Dispatcher.Invoke(() => ShowCrash(a.ExceptionObject as System.Exception, "in a background thread", canGoOn: false));
                }
                catch (System.Exception)
                {
                }
            };
            var options = new StartOptions();
            var args = e.Args;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--pid" when i + 1 < args.Length: options.Pid = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--wait": options.Wait = true; break;
                    case "--follow": options.Follow = true; break;
                    case "--theme" when i + 1 < args.Length: options.Theme = args[++i]; break; // dark or light (the VS extension: as Visual Studio's) // after the program ends: wait for the next one (the VS extension: every F5)
                    case "--snapshot" when i + 1 < args.Length: options.SnapshotFile = args[++i]; break;
                    case "--after" when i + 1 < args.Length:
                        options.SnapshotAfter = args[++i].Split(';').Select(t => double.Parse(t, CultureInfo.InvariantCulture)).ToList();
                        break;
                    case "--dump" when i + 1 < args.Length: options.DumpFile = args[++i]; break;
                    // How deep the dump's trees go (default 12): all of them for exact counts (check\callcounts).
                    case "--dump-levels" when i + 1 < args.Length && int.TryParse(args[i + 1], out int levels): options.DumpLevels = levels; i++; break;
                    case "--select-thread" when i + 1 < args.Length: options.SelectThread = args[++i]; break;
                    case "--show" when i + 1 < args.Length: options.Show = args[++i]; break;
                    case "--stacks-animate": options.StacksAnimate = true; break;
                    case "--stacks-scroll" when i + 1 < args.Length: options.StacksScroll = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--stacks-open-all": options.StacksOpenAll = true; break;
                    case "--stacks-fold" when i + 1 < args.Length: options.StacksFold = args[++i]; break; // folds the frames of functions with this in their name
                    case "--stacks-top-down": break; // the default now (kept for scripts)
                    case "--stacks-hide" when i + 1 < args.Length: options.StacksHide = args[++i]; break; // libraries not shown, "std;boost::asio"
                    case "--source-of" when i + 1 < args.Length: options.SourceOf = args[++i]; break; // what opening this function would start (tests)
                    case "--init-exit-picture": options.InitExitPicture = true; break; // the before/after main window as a picture at each snapshot
                    case "--stacks-bottom-up": options.StacksBottomUp = true; break; // as a stack grows: the deepest frame on top
                    case "--record" when i + 1 < args.Length: options.RecordFile = args[++i]; break;
                    case "--replay" when i + 1 < args.Length: options.ReplayFile = args[++i]; break;
                    case "--replay-at" when i + 1 < args.Length: options.ReplayAt = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--replay-steps" when i + 1 < args.Length: options.ReplaySteps = int.Parse(args[++i], CultureInfo.InvariantCulture); break; // that many steps along the trail
                    case "--replay-moves" when i + 1 < args.Length: options.ReplayMoves = args[++i]; break; // s step, i into, o over, u out, h hand-over, b back
                    case "--replay-start-at" when i + 1 < args.Length: options.ReplayStartAt = args[++i]; break; // "thread kind;function": as a right click on its row
                    case "--replay-back" when i + 1 < args.Length: options.ReplayBack = int.Parse(args[++i], CultureInfo.InvariantCulture); break; // ... then that many back
                    case "--replay-lanes" when i + 1 < args.Length: options.ReplayLanes = args[++i]; break; // "from,to[,open]" seconds: the threads over time zoomed to that (open: all lanes opened)
                    case "--stacks-search" when i + 1 < args.Length: options.StacksSearch = args[++i]; break; // as typed into the search box
                    case "--stacks-jump-at" when i + 1 < args.Length: options.StacksJumpAt = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break; // the first link chip clicked after that many seconds
                    case "--stacks-expand-all": options.StacksExpandAll = true; break;
                    case "--stacks-scroll-test": options.StacksScrollTest = true; break;
                    case "--overview-height" when i + 1 < args.Length: options.OverviewHeight = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break; // for tests
                    case "--test-expand-all" when i + 1 < args.Length: options.TestExpandAll = int.Parse(args[++i]); break; // for tests: N clicks on the first box's ⊞ / ⊟, from 12 s, 2 s apart
                    case "--text-size" when i + 1 < args.Length: options.TextSize = double.Parse(args[++i], CultureInfo.InvariantCulture); break; // percent, this run only (not saved)
                    case "--window-width" when i + 1 < args.Length: options.WindowWidth = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break; // for tests: the window this wide (the toolbar's overflow)
                    case "--test-select" when i + 1 < args.Length: options.TestSelect = args[++i]; break; // for tests: "seconds;kind;function;Down Right Copy ...": a row selected, then keys and commands
                    case "--test-keys" when i + 1 < args.Length: options.TestKeys = args[++i]; break; // for tests: "seconds:Down,Down,Enter": keys from the thread filter on
                    case "--test-ribbon" when i + 1 < args.Length: options.TestRibbon = args[++i]; break; // for tests: "Home,settings,min": a tab, the settings (a picture), the ribbon folded
                    case "--test-mouse": options.TestMouse = true; break; // for tests: the mouse moving over the page all the time
                    case "--test-click-kind" when i + 1 < args.Length: options.TestClickKind = args[++i]; break; // for tests: "name@seconds": a click on its eye in the left pane
                    case "--test-initexit-open" when i + 1 < args.Length: options.TestInitExitOpen = double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break; // for tests: the before/after main window opened that many seconds in (kept open: it follows the updates)
                    case "--test-endpoint" when i + 1 < args.Length: options.TestEndpoint = args[++i]; break; // for tests: "kind;file;seconds[;steps]": its I/O panel, that file's first function selected, then steps ("click data, Left, filter csv")
                    case "--test-resize" when i + 1 < args.Length: options.TestResize = args[++i]; break; // for tests: "kind;dx;dy;seconds": its box's corner dragged
                    case "--test-menu" when i + 1 < args.Length: options.TestMenu = args[++i]; break; // for tests: "kind;function;+ − ⊞": row menu items, 12 s in, 2 s apart
                    case "--test-threads" when i + 1 < args.Length: options.TestThreads = args[++i]; break; // for tests: "kind;item[;item...]": a box's threads menu, an item clicked 8 s in, the next 4 s later
                    case "--test-steps" when i + 1 < args.Length: options.TestSteps = args[++i]; break; // for tests: "log|name step|name step ...": what the user does, from the first page on (MainWindow.TestSteps.cs)
                    case "--test-own" when i + 1 < args.Length: options.TestOwn = args[++i]; break; // for tests: "kind;function": an own box for its call 12 s in, the kind's box closed 15 s in
                    case "--pick" when i + 1 < args.Length: options.PickKind = args[++i]; break; // for tests: a click on the overview's boxes whose name contains this, 15 s in
                    case "--reset-at" when i + 1 < args.Length: options.ResetAt = double.Parse(args[++i], CultureInfo.InvariantCulture); break; // for tests: the Reset button, N seconds in
                    case "--stacks-open-trees": options.StacksOpenTrees = true; break; // for tests: no cards
                    case "--stacks-all-boxes": options.StacksAllBoxes = true; break; // all boxes shown (no cards, path lines or idle chips): the checks
                    case "--stacks-level-steps" when i + 1 < args.Length: options.StacksLevelSteps = args[++i]; break; // for tests: "++-": Expand / Collapse one level, a step every 2 s from 10 s
                    case "--stacks-hover-at": { var xy = args[++i].Split(','); options.StacksHoverAt = new System.Windows.Point(double.Parse(xy[0], System.Globalization.CultureInfo.InvariantCulture), double.Parse(xy[1], System.Globalization.CultureInfo.InvariantCulture)); break; }
                    case "--stacks-collapse-all": options.StacksCollapseAll = true; break; // as the Collapse all button, 15 s in // as the Expand all button, 10 s in
                    case "--stacks-dump" when i + 1 < args.Length: options.StacksDump = args[++i]; break;
                    case "--stacks-layout" when i + 1 < args.Length: options.StacksLayout = args[++i]; break;
                    case "--stacks-text" when i + 1 < args.Length: options.StacksText = args[++i]; break;
                    case "--hot-log" when i + 1 < args.Length: options.HotLog = args[++i]; break; // for comparisons: the hottest functions at every page, to this file
                    case "--lossless": LiveSession.Lossless = true; break; // experiment: keep the start hold longer (no guarantee: docs/GUIDE.md, Known limits)
                    case "--no-mute": LiveSession.NoMute = true; break;    // experiment: the viewer mutes nothing
                    case "--record-deeper" when i + 1 < args.Length: options.RecordDeeper = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                }
            }
            s_testRun = options.SnapshotFile != null;
            new MainWindow(options).Show();
            if (e.Args.Contains("--test-crash")) // for tests: an error in the window 3 s in (the dialog)
            {
                var timer = new System.Windows.Threading.DispatcherTimer { Interval = System.TimeSpan.FromSeconds(3) };
                timer.Tick += (s, a) =>
                {
                    timer.Stop();
                    throw new System.InvalidOperationException("A test error (--test-crash).");
                };
                timer.Start();
            }
        }
    }

    partial class App
    {
        static bool s_testRun; // --snapshot: no dialog (nobody to answer it)
        static System.DateTime s_lastCrash;
        static int s_crashesInARow;

        // The dialog; true: go on. The same error again and again (in drawing: at every frame) offers only to close.
        static bool ShowCrash(System.Exception? e, string where, bool canGoOn)
        {
            if (s_testRun)
                return false;
            var now = System.DateTime.Now;
            s_crashesInARow = (now - s_lastCrash).TotalSeconds < 10 ? s_crashesInARow + 1 : 1;
            s_lastCrash = now;
            try
            {
                var dialog = new CrashDialog(CrashDialog.Report(e, where), canGoOn && s_crashesInARow <= 3);
                dialog.ShowDialog();
                return dialog.GoOn;
            }
            catch (System.Exception)
            {
                return false;
            }
        }

        static void WriteCrash(System.Exception? e)
        {
            try
            {
                string folder = System.IO.Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "ThreadInsight");
                System.IO.Directory.CreateDirectory(folder);
                System.IO.File.AppendAllText(System.IO.Path.Combine(folder, "crash.txt"),
                    $"{System.DateTime.Now:yyyy-MM-dd HH:mm:ss}{System.Environment.NewLine}{e}{System.Environment.NewLine}{System.Environment.NewLine}");
            }
            catch (System.Exception)
            {
            }
        }
    }

    public sealed class StartOptions
    {
        public int? Pid;
        public bool Wait;
        public string? SnapshotFile;
        public bool Follow;
        public string? Theme;
        public List<double> SnapshotAfter = new List<double> { 4 };
        public string? DumpFile;
        public int DumpLevels = 12;
        public bool StacksExpandAll;
        public System.Windows.Point? StacksHoverAt; // for tests: where the mouse is in the scroll test's picture
        public string? StacksLevelSteps;
        public bool StacksOpenTrees;
        public bool StacksAllBoxes;
        public string? PickKind;
        public int TestExpandAll;
        public string? TestOwn;
        public string? TestSteps;
        public string? TestThreads;
        public string? TestMenu;
        public string? TestResize;
        public string? TestEndpoint;
        public double? TestInitExitOpen;
        public string? TestClickKind;
        public bool TestMouse;
        public string? TestRibbon;
        public string? TestKeys;
        public string? TestSelect;
        public double WindowWidth;
        public double TextSize;
        public double OverviewHeight;
        public double ResetAt = double.NaN;
        public bool StacksScrollTest; // for tests: before the last snapshot, the page scrolled through as the wheel does, timed
        public bool StacksBottomUp;
        public string? StacksHide;
        public bool InitExitPicture;
        public string? SourceOf;
        public string? StacksSearch;
        public string? RecordFile;   // record the session to this file from the attach on
        public string? ReplayFile;   // play this recording at the start
        public double ReplayAt = double.NaN; // ... at this many seconds after its start
        public string? ReplayLanes;
        public int ReplaySteps, ReplayBack;
        public string? ReplayMoves, ReplayStartAt;
        public double StacksJumpAt = double.NaN;
        public bool StacksCollapseAll;
        public string? StacksFold;
        public string? StacksLayout; // the boxes' places at each snapshot, appended (for tests)
        public string? StacksDump;
        public string? StacksText; // the stacks page as text with the program's names (the test apps' checks)
        public string? HotLog;     // for comparisons with a sampling profiler: the hottest functions (own time) at every page
        public int RecordDeeper;
        public string? SelectThread; // "kind;n": show the n-th thread of that block alone
        public bool StacksOpenAll;   // parallel stacks: all calls opened (as after a click on each ▸)
        public double StacksScroll = double.NaN; // parallel stacks: scrolled down to this for the snapshots
        public bool StacksAnimate;   // parallel stacks: the replay of a call in all boxes (a snapshot catches a moment of it)
        public string? Show;         // "stacks", "all" or a thread kind: its box at the start
    }
}
