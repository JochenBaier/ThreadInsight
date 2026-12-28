// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ThreadInsight.Core;

namespace ThreadInsight.Diagram
{
    /// <summary>
    /// Where all threads are right now, like Visual Studio's Parallel Stacks but live: each thread's
    /// stack (its recorded frames, outermost first), the stacks merged where they start the same. A
    /// box is a run of frames the same threads share ("3 threads"), the deepest frame at its top; an
    /// arrow goes up from a box to each box its threads go on to. Where a thread's stack ends, its top
    /// frame is marked, with how long it waits there (⏳) or runs; red when stuck, amber when overdue.
    /// A dashed red arrow goes from a thread waiting for a lock to the box of the thread holding it.
    /// The roots (one per thread kind) are laid out left to right in rows as wide as the page.
    /// So that it can be read while threads move all the time: every place a thread was in keeps its
    /// box until it is closed (its ×), so the layout only changes when a new place shows up; a box
    /// is greyed when no thread was there for ActiveSeconds (and normal again when one comes), its
    /// header's blue marker pulses while threads come; the header says how many threads are there
    /// now and how many on average over the last AverageSeconds ("now 2 · Ø 3,4").
    /// An OS call at the end of a stack (a signal, a wait, I/O), with the library frames leading to it,
    /// is a row of the box of the own function that makes it ("SetEvent", in blue), not a box of its own: a
    /// function that signals and then waits does not split its box. Likewise the steps of a function:
    /// a call it makes every time (as often as it is called itself) that leads straight to its OS calls
    /// (RingBuffer::push → WaitForSingleObject, then Job::wait → WaitForSingleObject) is a row of its box;
    /// only real alternatives (different calls in different rounds) and calls that branch further split.
    /// What threads do between two updates (an asio handler that runs for a millisecond) is seldom
    /// where they are at an update: so the own functions and OS calls whose call count grew since the
    /// last update are places too (ShowCalls), with their whole path from the call tree. A dashed
    /// green arrow goes from the thread kind that started threads (CreateThread, std::thread) to the
    /// kind it started; started kinds come right after their starter.
    /// What the program reads and writes outside itself (a socket, files, a pipe, the console) is a
    /// small box right of the box whose rows make the calls, an arrow from it to each row that reads
    /// (recv, ReadFile, accept) and from each row that writes (send, WriteFile, connect) to it.
    /// </summary>
    public sealed partial class ParallelStacksView : FrameworkElement
    {
        const double InitStripHeight = 26;
        /// <summary>The before/after main links on top of the workspace (off: they are in the thread tree).</summary>
        public bool ShowInitStrip { get; set; }
        const double GroupHeight = 24, GroupGap = 14, GroupIndent = 18, StartGap = 46, RegionGap = 36, BusGap = 40,
            Pad = 16, RowHeight = 20, HeaderHeight = 22, IdsHeight = 17, ChipGap = 4, HGap = 24, VGap = 30, BandGap = 52,
            MinBoxWidth = 130, MaxBoxWidth = 440, StartWidth = 480, StartHeight = 320, BoxGap = 24, TextPad = 8, WaitGap = 14, KeepSeconds = 600, GreySeconds = 60, AverageSeconds = 5, ActiveSeconds = 2, Faded = 0.4,
            StepShare = 0.9, // a call made at least this often per call of its caller is a step of it
            StepKeep = 0.8,  // ... and stays one down to this share (at the limit it was a row at one update, a box at the next)
            LoopFactor = 1.5, // a call made this much more often than its caller: the caller runs a loop
            MinCalls = 3,     // whole calls of a function recorded before steps are told by them (else by counts)
            MinLoopShare = 0.5, // a loop arrow is shown when the loop is in this share of the calls
            ShortCallMs = 1, // an own call shorter than this on average is a helper (a RAII lock, a getter), not a place
            HandlerLevels = 3, // the own calls of a handler shown however short: these levels below it
            MaxWays = 8,       // boxes a box goes on to at most; the rarer ways as one row ("+ 12 more ways")
            RecentSeconds = 10, // the replay: only the calls made in the last this many seconds
            LineStep = 9,      // the call lines left of the rows: a column each (nested ones right of the outer one)
            OpenIndent = 12;   // a row in an opened call ([−]): this much right per opened call it is in

        static Brush Background => Theme.Brush("Page");
        static Brush BoxFill => Theme.Brush("Panel");
        static Brush CallBrush => Theme.Cached("ParallelStacksView.CallBrush", () => Freeze(new SolidColorBrush(Theme.C(0x7F, 0x77, 0xDD))));
        static Pen CallPen => Theme.Cached("ParallelStacksView.CallPen", () => Freeze(new Pen(CallBrush, 1)));
        static Pen CallRunPen => Theme.Cached("ParallelStacksView.CallRunPen", () => Freeze(new Pen(CallBrush, 2.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }));
        static Pen CallDotPen => Theme.Cached("ParallelStacksView.CallDotPen", () => Freeze(new Pen(CallBrush, 1.3)));
        static Pen TogglePen => Theme.Cached("ParallelStacksView.TogglePen", () => Freeze(ChevronPen(new SolidColorBrush(Theme.C(0x6A, 0x73, 0x7D)), 1.4)));
        static Pen LoopRunPen => Theme.Cached("ParallelStacksView.LoopRunPen", () => Freeze(new Pen(new SolidColorBrush(Theme.C(0x7A, 0x4F, 0xB0)), 2.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }));
        static Brush HeaderFill => Theme.Brush("Header");
        static Brush HoverHeaderFill => Theme.Brush("HeaderHover");
        static Pen BoxPen => Theme.Pen("FieldLine", 1);
        static Pen HoverPen => Theme.Pen("HoverLine", 1);
        static Pen StuckPen => Theme.Pen("BadLine", 1.5);
        static Pen OverduePen => Theme.Pen("WarnLine", 1.5);
        static Brush ArrowBrush => Theme.Cached("ParallelStacksView.ArrowBrush", () => Freeze(new SolidColorBrush(Theme.C(0x3A, 0x42, 0x4C))));
        static Pen ArrowPen => Theme.Cached("ParallelStacksView.ArrowPen", () => Freeze(new Pen(ArrowBrush, 1.3)));
        static Brush FadedArrowBrush => Theme.Cached("ParallelStacksView.FadedArrowBrush", () => Freeze(new SolidColorBrush(Theme.C(0xB8, 0xC0, 0xCA))));
        static Pen FadedArrowPen => Theme.Cached("ParallelStacksView.FadedArrowPen", () => Freeze(new Pen(FadedArrowBrush, 1)));
        static Brush LockBrush => Theme.Cached("ParallelStacksView.LockBrush", () => Freeze(new SolidColorBrush(Theme.C(0xC6, 0x28, 0x28))));
        static Pen LockPen => Theme.Cached("ParallelStacksView.LockPen", () => Freeze(new Pen(LockBrush, 1.5) { DashStyle = DashStyles.Dash }));
        static Brush TextBrush => Theme.Brush("Text");
        static Brush DimTextBrush => Theme.Brush("Muted");
        static Brush WarningBrush => Theme.Brush("BadText");
        static Brush OsBrush => Theme.Cached("ParallelStacksView.OsBrush", () => Freeze(new SolidColorBrush(Theme.C(0x4A, 0x67, 0x93))));
        static Brush StuckBrush => Theme.Brush("BadText");
        static Brush OverdueBrush => Theme.Cached("ParallelStacksView.OverdueBrush", () => Freeze(new SolidColorBrush(Theme.C(0xA8, 0x6A, 0x00))));
        static Brush LoopBrush => Theme.Cached("ParallelStacksView.LoopBrush", () => Freeze(new SolidColorBrush(Theme.C(0x7A, 0x4F, 0xB0))));
        static Pen LoopPen => Theme.Cached("ParallelStacksView.LoopPen", () => Freeze(new Pen(LoopBrush, 1.3)));
        static Brush GroupFill => Theme.Cached("ParallelStacksView.GroupFill", () => Freeze(new SolidColorBrush(Theme.C(0xE9, 0xED, 0xF2))));
        static Brush SubGroupFill => Theme.Cached("ParallelStacksView.SubGroupFill", () => Freeze(new SolidColorBrush(Theme.C(0xF1, 0xF3, 0xF6))));
        static Brush ChipFill => Theme.Brush("Header");
        static Brush ChipSelectedFill => Theme.Brush("Selected");
        static Pen ChipPen => Theme.Pen("Line", 1);
        static Brush ActiveBrush => Theme.Cached("ParallelStacksView.ActiveBrush", () => Freeze(new SolidColorBrush(Theme.Color("Read"))));
        static Brush IdleMarkerFill => Theme.Cached("ParallelStacksView.IdleMarkerFill", () => Freeze(new SolidColorBrush(Theme.C(0xDD, 0xE1, 0xE6))));
        static Pen IdleMarkerPen => Theme.Cached("ParallelStacksView.IdleMarkerPen", () => Freeze(new Pen(Freeze(new SolidColorBrush(Theme.C(0xD3, 0xD8, 0xDE))), 1)));
        static Brush IoFill => Theme.Cached("ParallelStacksView.IoFill", () => Freeze(new SolidColorBrush(Theme.C(0xF5, 0xF1, 0xE8))));
        static Brush IoBrush => Theme.Cached("ParallelStacksView.IoBrush", () => Freeze(new SolidColorBrush(Theme.C(0x7A, 0x66, 0x44))));
        static Pen IoPen => Theme.Cached("ParallelStacksView.IoPen", () => Freeze(new Pen(new SolidColorBrush(Theme.C(0xA8, 0x9C, 0x84)), 1)));
        static Pen IoArrowPen => Theme.Cached("ParallelStacksView.IoArrowPen", () => Freeze(new Pen(IoBrush, 1.1)));
        static readonly Typeface Font = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        // Icons (Windows 10/11's icon font): the endpoints button in a box's header, a hard drive.
        // The I/O button's icon: the ribbon's (one icon for one action everywhere; a hard disk before).
        static readonly Size IoIconSize = new Size(12, 12);
        static readonly Typeface BoldFont = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        // The rows' function names: Segoe UI 12, the application's semibold, library and OS calls regular (Cascadia Mono looked small and uneven next to the rest, and took more room for long C++ names).
        static readonly Typeface NameFont = Font;
        static readonly Typeface NameBoldFont = BoldFont;
        const double NameSize = 12;

        // What the threads' deadlock is called, the surest first: "deadlock", "probably deadlocked", "blocked by a deadlock".
        static string DeadlockText(IEnumerable<ThreadNow> threads) =>
            threads.Where(t => t.Status.Deadlock || t.Status.Blocked).OrderByDescending(t => (t.Status.Deadlock ? 2 : 0) + (t.Status.DeadlockProven ? 1 : 0))
                .Select(t => t.Status.DeadlockText).FirstOrDefault() ?? "";

        // ", 2 stuck (deadlock)": what the picture shows in red, in the text too.
        static string StuckText(List<ThreadNow> threads)
        {
            int stuck = threads.Count(t => t.Status.Stuck);
            string deadlock = DeadlockText(threads);
            return stuck == 0 ? "" : $", {stuck} stuck" + (deadlock.Length > 0 ? $" ({deadlock})" : "");
        }

        // A thread now: its frames (outermost first) and its status (wait, stuck, lock owner).
        internal sealed class ThreadNow
        {
            public uint Id;
            public string Kind = "";
            public List<CallTreeNode> Frames = new List<CallTreeNode>();
            public ThreadCallTree Status = null!;
        }

        // A place threads were in lately: a stack (its frames' names), with the threads in it now and
        // how many were there on average.
        sealed class Place
        {
            public string Key = "";
            public string Kind = "";
            public List<CallTreeNode> Frames = new List<CallTreeNode>();
            public readonly List<ThreadNow> Now = new List<ThreadNow>();
            public double Average;
            public DateTime LastSeen;
            public readonly Dictionary<uint, DateTime> Seen = new Dictionary<uint, DateTime>(); // the threads seen here, last time
            // Its frames without an OS call at the end (and the library frames leading to it): the
            // boxes are built from these; the OS call is a row of the last box.
            public List<CallTreeNode> Core = new List<CallTreeNode>();
            public CallTreeNode? Leaf;
            public CallTreeNode? Head;         // the call of the last core frame the OS call is made in (its first frame after the core)
            public string Via = "";            // the library frames between, "condition_variable::wait → …"

            public void Split()
            {
                Core = Frames.ToList();
                Leaf = null;
                Head = null;
                Via = "";
                if (Core.Count < 2 || Core[Core.Count - 1].Os == OsKind.None)
                    return;
                Leaf = Core[Core.Count - 1];
                Core.RemoveAt(Core.Count - 1);
                Head = Leaf;
                var via = new List<string>();
                // Not on a path of library code only: its library frames are all there is (spdlog's queue
                // worker: its wait, writes and file opens hung at std::thread's _Invoke). A library thread
                // running own code (std::async's Fetch) folds them as anywhere: "Fetch → Sleep".
                bool libraryThread = Kind.StartsWith("library thread", StringComparison.Ordinal) && Core.All(f => f.IsLibrary);
                while (!libraryThread && Core.Count > 1 && Core[Core.Count - 1].IsLibrary && Core[Core.Count - 1].Os == OsKind.None)
                {
                    Head = Core[Core.Count - 1];
                    via.Insert(0, ViewText.Short(Core[Core.Count - 1].Function));
                    Core.RemoveAt(Core.Count - 1);
                }
                Via = string.Join(" → ", via);
            }
        }

        // The OS calls made at a frame of a box, and its steps, one row each.
        sealed class Leaf
        {
            public CallTreeNode Node = null!;  // the OS call, or the step's last own frame
            public string Name = "";           // the OS call ("" for a step without one)
            public string Label = "";          // what the row says: "SetEvent", "RingBuffer::push → WaitForSingleObject"
            public string? Full;               // the label with all frames (Label leaves runs of library frames out: "…")
            public int Order = -1;             // where its call is in the program's order (the rows: the last call on top)
            public bool Block;                 // a row of a step with steps of its own (Order: the step's)
            public List<CallTreeNode> Chain = null!; // the frames the label names before the OS call (set where it is made)
            public CallTreeNode? Head;         // the call of the frame the row is at that it belongs to (for the loop arrows)
            public int Seq;                    // ... its place in the step's rows, from the top
            public int Depth = 1;              // how deep below the frame it is a row of: 1 its call, 2 a call of that, ...
            public IReadOnlyList<string> Via = Array.Empty<string>();
            public IReadOnlyList<(string Name, bool In)> Io = Array.Empty<(string, bool)>(); // the endpoints its OS call reads (In) or writes
            public int More;                   // a row for ways not drawn as boxes (too many): how many
            public string? SelfStart;          // its CreateThread starts threads of its own kind: "starts ×4 of its own kind"
            public double Share = double.NaN;  // a row of a short way made in some calls only: in this share of them
            public string? Bare;               // with a share: its label without it (Label is Bare + "  · 75 %")
            public List<ThreadNow> Threads = null!; // there now (set where it is made)
            public double Average;
            public DateTime LastSeen;
            // Its label's width (bold, 11.5), for the label measured (the same string: a kept box's rows keep their label
            // unless its text changed) and whether the aliases were shown.
            public string? WidthOf;
            public bool WidthAliases;
            public double Width, WidthDpi;
            public string? ChipsShown;         // its link chips as measured (WidestDigits of their texts): a kept box's compared
            public bool ChipsKnown;            // ChipsShown made for this update (a box built or kept): its chips' width from it
            public string? ChipsWidthOf;       // the ChipsShown its chips' width was measured for (and at WidthDpi)
            public double ChipsWidth, ChipsDpi;
            // Its nodes' places in its kind's order (PageIndex.Order; a kept box's rows go to the next update's nodes).
            public int NodeOrd = -1, HeadOrd = -1, CallerOrd = -1; // its caller's: the share's
            public int[] ChainOrd = Array.Empty<int>();
        }

        // Where the places of a box went different ways, and what the step rule made of it (for the
        // anonymized page text).
        sealed class Decision
        {
            public CallTreeNode Parent = null!;
            public long Rounds;
            public CallTreeNode? RoundsFrom;   // the call the rounds are counted from (null: the parent's own count)
            public long WholeCalls;            // the parent's whole calls, all functions of its name (template instances)
            public readonly HashSet<CallTreeNode> AsRows = new HashSet<CallTreeNode>(); // short ways shown as rows with their share
            public bool Once;                  // the parent was called once and returned: all its calls are steps
            public bool NoRound;               // the parent's round was not used: it calls others as often as the round's calls
            public readonly List<(CallTreeNode Head, long Count, string Fold, bool Step, long Present)> Ways = new List<(CallTreeNode, long, string, bool, long)>();
        }

        // A run of frames the same places share.
        sealed class Box
        {
            public readonly List<Decision> Decisions = new List<Decision>();
            public string Key = "";                                   // the frames from the root: stable across updates
            public string Alias = "";                                 // its anonymized name ("L7"), right in its header
            public string Kind = "";
            public int KindThreads;                                   // threads of its kind now
            public uint KindThread;                                   // ... the one, when it is one
            public List<(uint Id, bool Here)> Ids = new List<(uint, bool)>(); // threads seen in it lately, by id; Here: now (or in the last 2 s)
            public int IdLines;                                       // lines of thread labels below the header (always 1: the box keeps its height)
            public bool Chip;                                         // its threads as one button ("Threads: 2 ▾"): a click lists them
            // The loop arrows: the rows (top to bottom) one spans, its repetitions, and how deep the
            // looping call is (the outer loop, its caller higher up, is drawn left of the inner one).
            public readonly List<(int First, int Last, string Label, int Depth)> Loops = new List<(int, int, string, int)>();
            public double Indent, LoopLabels;                         // the rows' text right of the loop arrows; the widest repetitions label
            public bool ShortLoops;                                   // a scrolling box: its loop labels shortened (ShortLoopLabel)
            // Per loop its column (loops on rows apart share one), and where each column starts (from the box's left).
            public int[] LoopColumn = Array.Empty<int>();
            public double[] ColumnAt = Array.Empty<double>();
            // Per row (top to bottom) the row it is called in (-1: the box's first frame), and the call
            // lines: a function making two or more calls of code (not only OS calls), its row, its calls'
            // rows (bottom up: in order), the line's column; the column strip's width.
            public int[] CallerOf = Array.Empty<int>();
            public readonly List<(int Caller, List<int> Calls, int Column)> Lines = new List<(int, List<int>, int)>();
            public double Gutter;
            public int[] Column = Array.Empty<int>();                 // per row: the column its calls' line runs in (-1: none)
            public int[] RingColumn = Array.Empty<int>();             // per row: the column of its dot or ring (its caller's line)
            public readonly Dictionary<int, List<int>> Kids = new Dictionary<int, List<int>>(); // per row: its calls of code (bottom up)
            public int LineRoot = -1;                                 // the row the lines start at (the box's first frame)
            // Collapsed calls: all rows and loops (Rows and Loops: the visible ones), the structure of all
            // (for the text), per visible row its toggle (0 none, 1 collapsed, 2 open), its key, the rows
            // hidden in it, the threads in them; per row of all the visible row it is shown in.
            public List<(int Index, Leaf? Leaf)>? AllRows;
            public List<(int First, int Last, string Label, int Depth)>? AllLoops;
            public List<(int Caller, List<int> Calls, int Column)> AllLines = new List<(int, List<int>, int)>();
            public int[] Toggle = Array.Empty<int>();
            public string[] ToggleKey = Array.Empty<string>();
            // Per toggle key of its rows (also hidden ones): the keys of the rows with a [+] / [−] below that row, as a list
            // and as a set; null: not one of this box's keys (Collapse; kept until the next one).
            public Func<string, (string[] Keys, HashSet<string> Set)?> KeysBelow = _ => null;
            public List<string> Foldable = new List<string>(); // every row that can be opened (also inside folded ones)
            public List<string> FrameFoldable = new List<string>(); // every row that is open until folded (a frame or step that calls something)
            public int[] HiddenIn = Array.Empty<int>();
            public int[] MoreCount = Array.Empty<int>(); // per shown row with a [+] / [−]: its calls as rows ("+N")
            public int[] OpenAdds = Array.Empty<int>(); // per folded row: the rows its [+] shows (one level, what the rows below keep folded not)
            public int[] LinksIn = Array.Empty<int>();  // a folded row: the links to other threads in what it hides ("⇄ 3")
            public string?[] HiddenNote = Array.Empty<string?>();
            public List<ThreadNow>[] Inside = Array.Empty<List<ThreadNow>>();
            public int[] SlotOf = Array.Empty<int>();
            public List<int>?[] MergedRows = Array.Empty<List<int>?>(); // per shown row: the rows of the same OS call merged into it (AllRows' indices)
            public double ToggleRoom;
            public readonly List<(double X, double Right, double Top, double Bottom)> LoopAt = new List<(double, double, double, double)>(); // per loop arrow: where drawn
            // Kept between draws (a draw is made for every few screens scrolled and every update's numbers; all rows of
            // Godot's main box opened, these took seconds each draw): per loop the loops it is inside of (for the
            // layout it was made for), per row whether it was called lately (for the numbers and the layout).
            // A box taller than the window (a box with all its calls opened made the page kilometres
            // long): its height limited, its rows scrolled inside it. RowsView: the height its rows are shown in (infinite:
            // all, it does not scroll); RowsHeight: all its rows'; ScrollY: how far they are scrolled up; its scroll bar.
            public double RowsView = double.PositiveInfinity;
            public double RowsHeight;
            public double ScrollY;
            public bool Scrolls => !double.IsPositiveInfinity(RowsView);
            // Rows wider than the box (scrolled sideways instead of names cut): ExtraX, how much wider
            // its rows are than it shows; ScrollX, how far they are scrolled left; a scroll bar under them. The names, their
            // [+] squares, chips and call lines scroll; the loop arrows at the left and the count and time columns stay.
            public double ExtraX;
            public double ScrollX;
            public bool ScrollsX => ExtraX > 0;
            public double RowsWidth = double.NaN;                     // its widest row (the last full layout's; a resize uses it)
            // Kept from the last page (its kind's shape the same: KeepBox): its rows as they are, refreshed. Shape and
            // Hidden: what it was built from (its kind's shape, the functions hidden everywhere); LoopOwners: per loop of
            // AllLoops the call whose loop it is (its label made again); Shown: the rows of AllRows shown (Collapse).
            public long Shape, LabelsHash;
            public long HiddenFunctions;
            public bool Kept, TextsChanged;
            public bool WasKept; // made on an earlier page and kept since (not reset by Layout as Kept is): THREADINSIGHT_PERF
            public List<Place>? KeptPlaces;                          // kept on this page: its places (THREADINSIGHT_VERIFY_KEEP)
            public List<int> LoopOwners = new List<int>();
            public int[] Shown = Array.Empty<int>();
            public int BoxesFoldedAt = -1;                            // the folded frame the boxes it goes on to are hidden at (Collapse)
            public int FoldVersion = -1;
            public FoldBase? Fold;                                    // its rows' structure for Collapse (made once per AllRows)                              // the fold settings' version of its last Collapse
            public DateTime KeptAt;                                   // when KeepBox made its times again
            public double MeasuredDpi;                                // the dpi its widths were measured at
            public int OrderCount = -1, FrameOrd = -1;                // its kind's order's length when built (-1: not kept); its frame's place
            public List<(int Id, int Ord)> TreeOrds = new List<(int, int)>(); // its calls by id: their places
            public List<(int Index, Leaf Leaf)> ChipLeaves = new List<(int, Leaf)>(); // its rows with link chips (a link more: another shape)
            public string? FrameChips;                                // its frame row's chips (as ChipsShown)
            public double NestRoom, ChipRoom;                         // its deepest indentation, its widest chips (the same)
            public int[]? LoopInside;
            public int LoopInsideVersion = -1;
            public sbyte[]? Recent;                                   // per row: 0 not known yet, 1 recent, -1 not
            public object? RecentOf;
            public int RecentVersion = -1;
            public int[] Nest = Array.Empty<int>();                   // per visible row: opened calls ([−]) it is in
            public Box? Root;                                         // the root of its tree
            public readonly List<CallTreeNode> Frames = new List<CallTreeNode>(); // outermost first
            public List<Place> Places = new List<Place>();            // all places through it
            public List<ThreadNow> Threads = new List<ThreadNow>();   // the threads through it now
            public readonly List<ThreadNow> Ending = new List<ThreadNow>(); // the threads at its frames now
            public readonly List<bool> EndsAt = new List<bool>();     // per frame: a place ends in the frame itself
            public readonly List<List<ThreadNow>> EndingAt = new List<List<ThreadNow>>(); // per frame: the threads in it now
            public readonly List<List<Leaf>> LeavesAt = new List<List<Leaf>>(); // per frame: the OS calls it makes
            public readonly List<(int Index, Leaf? Leaf)> Rows = new List<(int, Leaf?)>(); // top to bottom
            public double Average;                                    // threads through it on average
            public DateTime LastSeen;
            public readonly List<Box> Children = new List<Box>();
            public List<Box>? AllChildren; // also the ones not shown: a frame of the box is folded (Children: the shown ones)
            public int IdleCount;          // boxes below it without a thread for IdleSeconds (left out unless opened: its chip)
            public int IdleThreads;        // the threads waiting in them
            public bool Tree;              // the whole call tree of its thread kind in one box (rows = its calls, in the program's order)
            public string? OwnFrom;        // a box of its own for a call (the row menu): that call's key
            public uint OwnThread;         // ... for this thread's calls only (0: for all threads without such a box)
            public HashSet<uint>? Taken;   // ... the threads that have such a box: not in this one
            public bool Shows(uint thread) => OwnThread != 0 ? thread == OwnThread : Taken == null || !Taken.Contains(thread);
            public Dictionary<int, CallTreeNode>? TreeNodes; // a tree box: its calls by node id, and their parents
            public Dictionary<int, int>? TreeParent;
            public bool PathStub;          // threads only pass through it (none ended in it for IdleSeconds): one line, "⋯ name"
            public int CardBelow;          // a tree's root shown as a card: the boxes below it, left out (its chip "▸ 30 boxes")
            public int TreeBoxes;          // a root: the boxes below it (a tree of CardBoxes and more has the chip, also when shown)
            public readonly List<(string Text, string Right, int State)> NowLines = new List<(string, string, int)>(); // a card: where its threads are now
            public string? Note;                                      // for threads without recorded frames
            public Box? Original;                                     // a copy of a starter at another module's band: the box itself
            public string CopyTitle = "";                             // a copy's one line: "main · copy of F1 in mariadbd.exe ↗"
            public string OriginalModule = "";
            public List<ThreadNow>? Outside;                          // its kind's threads outside the recorded code now (a line at the bottom)
            public bool Starting;                                     // the main thread before main (Unseen too: no calls shown)
            public bool Unseen;                                       // a thread that started others before the attach, no call seen since
            public bool Hidden;                                       // in a collapsed group: not drawn
            public readonly List<IoEnd> Io = new List<IoEnd>();       // the endpoints its rows read and write (its header's ⇄: a window)
            public double Width, Height, SubtreeWidth, SubtreeHeight;
            public double RowsRoom;   // its rows' area at least this high (a box of the start size: as high as it was, see _heightKept)
            // In its tree: its box's left from its subtree's left, its subtree's left from its parent's
            // subtree's left, and its children's bottoms above its own bottom.
            public double BoxX, Offset, ChildRise;
            public Rect Area;
        }

        // An endpoint a box's rows read from or write to: a socket, files, a pipe, the console. Not on the page (the
        // user: the boxes right of a box and their arrows moved into a window, opened by the ⇄ in the box's header).
        sealed class IoEnd
        {
            public string Name = "";                                  // "socket 127.0.0.1:102", "clients on :8080", "files data\*.csv"
            public readonly List<(int Row, bool In)> Rows = new List<(int, bool)>();
        }

        // The ⇄ in the headers of boxes with endpoints: a click opens the box's endpoints window.
        readonly List<(Rect Area, Box Box)> _ioButtons = new List<(Rect, Box)>();
        // Its threads' menu (the "Threads: n" button): a thread to a box of its own; its × puts it back
        // (per thread, for kinds of many threads; not buttons in the header).
        /// <summary>A thread to be shown in a box of its own (true), or back in its kind's box (false): its id.</summary>
        public event Action<uint, bool>? SplitRequested;

        /// <summary>A thread's own box shown or gone, as asked: after how many milliseconds (the session's next update).</summary>
        public event Action<double>? SplitShown;

        // A thread on its way to its own box or back: the wait cursor until a layout shows it (it took
        // long and nothing showed that it was coming).
        (uint Thread, bool Own, string? Key, DateTime At)? _splitPending; // Key: a call's own box for the thread, not its whole box

        void RequestSplit(uint thread, bool own)
        {
            // Back in the shared box: the own boxes of calls in its box go too (they came back with its next own box).
            if (!own)
                _ownBoxes.RemoveAll(o => ThreadCallTree.IsSplitName(o.Kind, out _, out uint of) && of == thread);
            Pending(thread, own, null);
            SplitRequested?.Invoke(thread, own);
        }

        // A call's own box for one of its threads (that box's threads menu): only this box, with the thread's own calls; the
        // call's shared own box goes on without them. The thread stays in its kind's box (its whole box opened too: two boxes
        // for one click).
        void RequestCallBox(Box b, uint thread)
        {
            if (!_ownBoxes.Contains((b.Kind, b.OwnFrom!, thread)))
                _ownBoxes.Add((b.Kind, b.OwnFrom!, thread));
            Pending(thread, true, OwnKey(b.Kind, b.OwnFrom!, thread));
            WantThreads();
            PageRequested?.Invoke();
        }

        /// <summary>A page asked for by a click: the session's next update at once, shown without waiting for the mouse to rest.</summary>
        public event Action? PageRequested;

        void Pending(uint thread, bool own, string? key)
        {
            var pending = (thread, own, key, DateTime.Now);
            _splitPending = pending;
            Mouse.OverrideCursor = Cursors.Wait;
            // No update comes (the program has ended, or is held): the cursor back after a while all the same.
            var giveUp = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            giveUp.Tick += (s, e) =>
            {
                giveUp.Stop();
                if (_splitPending == pending)
                {
                    _splitPending = null;
                    Mouse.OverrideCursor = null;
                }
            };
            giveUp.Start();
        }

        // After a layout: the thread's own box there (or gone) as asked, or the update never comes (its thread ended): the
        // cursor back.
        void NoteSplitShown()
        {
            if (_splitPending is not { } pending)
                return;
            bool there = pending.Key != null ? _boxes.Any(b => !b.Hidden && b.Key == pending.Key)
                : _boxes.Any(b => !b.Hidden && ThreadCallTree.IsSplitName(b.Kind, out _, out uint id) && id == pending.Thread);
            double ms = (DateTime.Now - pending.At).TotalMilliseconds;
            if (there != pending.Own && ms < 15000)
                return;
            _splitPending = null;
            Mouse.OverrideCursor = null;
            SplitShown?.Invoke(ms);
        }

        // Whether a box's threads can go to boxes of their own (a tree's box of its kind or a call's own box in it, not a copy).
        // From a call's own box the thread gets that call's box only (RequestCallBox).
        static bool CanSplit(Box b) =>
            b.Tree && b.Original == null && b.Note == null && !b.Key.StartsWith("copy:", StringComparison.Ordinal) && !ThreadCallTree.IsSplitName(b.Kind, out _, out _);
        EndpointsPanel? _endpoints; // the I/O panel (one: a box's I/O button shows that box's in it)
        readonly ToolTip _toolTip = new ToolTip { Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse };
        List<Box> _roots = new List<Box>();
        List<Box> _boxes = new List<Box>();
        Size _size;
        // Before an attach: what to do (it said "Waiting for the first update…" with nothing attached).
        string? _message = "Not attached: pick the program in the list at the top left and press Attach, or press Wait for next start and start it.";
        string? _hover;   // the box under the mouse (its key)
        // The marker of a box threads come to: pulses, as in the call tree.
        readonly SolidColorBrush _pulseFill = new SolidColorBrush(Theme.Color("Read"));
        readonly Pen _pulsePen = new Pen(new SolidColorBrush(Theme.Color("Read")), 1.2);
        static Brush HereBrush => Theme.Brush("Read"); // a thread there now, in the threads button and its menu
        uint _only;                                       // this thread is picked ("Only" in its box's threads menu; 0: none)
        uint Only
        {
            get => _only;
            set
            {
                if (_only == value)
                    return;
                _only = value;
                WantThreads();
            }
        }

        /// <summary>
        /// The threads whose own trees the session is to build: the one picked ("Only": the rows of its boxes show its own
        /// calls; the counts were all its kind's threads'), and those with a call's own box.
        /// </summary>
        public event Action<IReadOnlyCollection<uint>>? ThreadsWanted;

        void WantThreads() => ThreadsWanted?.Invoke(_ownBoxes.Select(o => o.Thread).Append(_only).Where(id => id != 0).Distinct().ToList());

        // The calls' own boxes that show some of the kind's threads only (one, or all but those with a box of their own): their
        // rows' nodes of this update by id, per box key.
        Dictionary<string, Dictionary<int, CallTreeNode>> _ownNodes = new Dictionary<string, Dictionary<int, CallTreeNode>>(StringComparer.Ordinal);

        // The call of an own box as its threads made it (all: the kind's node of it): one thread's, or the kind's without the
        // calls of the threads that have a box of this call. Null: the thread has no tree in this update, or never made the call
        // (made: false).
        CallTreeNode? OwnNode(StoryView story, (string Kind, string Key, uint Thread) own, CallTreeNode all, out bool made)
        {
            made = true;
            if (own.Thread != 0)
            {
                var root = story.CallTrees.Where(t => t.Thread == own.Kind).SelectMany(t => t.PerThread).FirstOrDefault(p => p.ThreadId == own.Thread && p.HasTree)?.Root;
                if (root == null)
                    return null;
                var stack = new Stack<CallTreeNode>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    var n = stack.Pop();
                    if (n.Id == all.Id)
                        return n;
                    foreach (var c in n.Calls)
                        stack.Push(c);
                }
                made = false;
                return null;
            }
            var taken = _ownBoxes.Where(o => o.Kind == own.Kind && o.Key == own.Key && o.Thread != 0).Select(o => OwnNode(story, o, all, out _)).OfType<CallTreeNode>().ToList();
            if (taken.Count == 0)
                return all;
            int threads = Math.Max(1, story.CallTrees.Where(t => t.Thread == own.Kind).Sum(t => t.Threads));
            return ThreadCallTree.Without(all, taken, threads, threads - taken.Count);
        }

        void NoteOwnNodes(string boxKey, CallTreeNode top)
        {
            var byId = new Dictionary<int, CallTreeNode>();
            var stack = new Stack<CallTreeNode>();
            stack.Push(top);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                byId[n.Id] = n;
                foreach (var c in n.Calls)
                    stack.Push(c);
            }
            _ownNodes[boxKey] = byId;
        }

        // The picked thread's own calls by the merged tree's node id, per kind (its own tree, of the update): empty until an
        // update has it.
        Dictionary<string, Dictionary<int, CallTreeNode>> _pickedNodes = new Dictionary<string, Dictionary<int, CallTreeNode>>(StringComparer.Ordinal);

        void NotePickedNodes(StoryView story)
        {
            var nodes = new Dictionary<string, Dictionary<int, CallTreeNode>>(StringComparer.Ordinal);
            if (_only != 0)
                foreach (var tree in story.CallTrees)
                    foreach (var one in tree.PerThread)
                        if (one.ThreadId == _only && one.HasTree && one.Root != null)
                        {
                            var byId = new Dictionary<int, CallTreeNode>();
                            var stack = new Stack<CallTreeNode>();
                            stack.Push(one.Root);
                            while (stack.Count > 0)
                            {
                                var n = stack.Pop();
                                byId[n.Id] = n;
                                foreach (var c in n.Calls)
                                    stack.Push(c);
                            }
                            nodes[tree.Thread] = byId;
                        }
            _pickedNodes = nodes;
        }

        // A row's calls: the picked thread's own in a box of its kind when the update has its tree (null: it did not make
        // that call), else all threads' (the node of this update).
        CallTreeNode? Counted(Box b, CallTreeNode n) =>
            _only != 0 && _pickedNodes.TryGetValue(b.Kind, out var byId) ? (byId.TryGetValue(n.Id, out var own) ? own : null) : Current(b, n);

        readonly List<(Rect Area, Box Box)> _menus = new List<(Rect, Box)>(); // the "Threads: n ▾" buttons
        // Groups of the roots: per module (exe, dll), in it per namespace when it has more than one.
        sealed class Group
        {
            public string Key = "", Title = "";
            public int Level;                 // 0: module (a band), 1: namespace (a column in it)
            public readonly List<Box> Roots = new List<Box>();
            public readonly List<Group> Children = new List<Group>();
            public Rect Header;
            // A band's bottom: the threads that started threads in it from outside its start trees
            // (main; a copy of a starter in another module), and the lines from them up to the trees.
            public readonly List<Box> Base = new List<Box>();
            public readonly List<(Box From, Box To, Start? Start)> Links = new List<(Box, Box, Start?)>();
            public double Bus;
        }
        List<Group> _groups = new List<Group>();
        // The workspace: the row each box was put in (by box key), and the page's width they were put in at.
        readonly Dictionary<string, int> _rowOf = new Dictionary<string, int>(StringComparer.Ordinal);
        double _rowsWrap;
        // The start tree in a module: a starter's root -> the roots of the thread kinds it started (above it).
        readonly Dictionary<Box, List<Box>> _startKids = new Dictionary<Box, List<Box>>();
        readonly HashSet<string> _collapsed = new HashSet<string>(StringComparer.Ordinal);
        string? _hoverGroup;
        Dictionary<uint, string> _names = new Dictionary<uint, string>(); // thread id -> its own name (SetThreadDescription)
        Box? _hoverMenu;
        readonly System.Windows.Controls.Primitives.Popup _pick = new System.Windows.Controls.Primitives.Popup
            { StaysOpen = false, AllowsTransparency = true, Placement = System.Windows.Controls.Primitives.PlacementMode.RelativePoint };
        readonly Dictionary<string, Place> _places = new Dictionary<string, Place>(StringComparer.Ordinal);
        // The calls that were steps of their caller at the last update (kind, the caller's path, the
        // call's function), and the ones of this update.
        HashSet<(string Kind, string Parent, string Way)> _wasStep = new HashSet<(string, string, string)>(), _stepNow = new HashSet<(string, string, string)>();
        // Per call: its count at the last page (a holder: one lookup per call and page, not two; Godot's 170,000 paths).
        readonly Dictionary<(string Kind, string Key), StrongBox<long>> _counts = new Dictionary<(string, string), StrongBox<long>>();
        // The same by path slot (PageIndex.Slots: the first place in Order with the path) for a kind while its shape is the
        // same: no path hashed per call and page (0.1 s with Godot). Values -1: not counted there (a global object's
        // constructor's calls, id 0). Its shape changed: back into _counts by the paths of the nodes then (Order), that page
        // by path, its values by slot for the next.
        readonly Dictionary<string, (long Shape, long[] Values, List<CallTreeNode> Order)> _countsByPlace =
            new Dictionary<string, (long, long[], List<CallTreeNode>)>(StringComparer.Ordinal);
        static readonly bool s_verifyCounts = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("THREADINSIGHT_VERIFY_COUNTS"));
        int _countsMismatches;
        readonly Dictionary<(string Kind, string Key), StrongBox<long>> _countsReference = new Dictionary<(string, string), StrongBox<long>>();
        // Per call (kind|path): its place in the program's order, given once when the call is first seen
        // (the order of the call tree then) and kept: numbering the tree anew at each update shifted
        // when paths came and went elsewhere, and rows changed places.
        // Keyed by the pair (kind, path), not by one string of both: that string was made anew for
        // every node at every update, three times, and for every row at every drawing.
        Dictionary<(string Kind, string Key), CallTreeNode> _current = new Dictionary<(string, string), CallTreeNode>(); // per call (kind|path): its node of this update
        double _sumRoom, _countRoom, _rightRoom; // the columns of a row: the calls below it, its call count, and how long ago (or the wait of threads there)
        double CountColumns => WaitGap + _sumRoom + WaitGap + _countRoom + WaitGap + _rightRoom;
        readonly HiddenCalls _hidden = new HiddenCalls();
        List<Start> _starts = new List<Start>();
        readonly Dictionary<(string From, string To), (int Count, string Site)> _keptStarts = new Dictionary<(string, string), (int, string)>();
        readonly Queue<(DateTime At, Dictionary<string, int> Counts)> _samples = new Queue<(DateTime, Dictionary<string, int>)>();
        object? _tip;     // what the tooltip shows now (box header or frame)

        public ParallelStacksView()
        {
            // No tooltips (they covered the rows and the replay); the text is in the rows.
            ToolTipService.SetInitialShowDelay(this, 300);
            Focusable = true; // the keys for the selected row (↑ ↓ ← → Enter F12 Ctrl+C Esc)
            FocusVisualStyle = null;
            _pick.PlacementTarget = this;
            AddVisualChild(_topLayer);
            AddVisualChild(_hoverLayer);
            AddVisualChild(_replay);
            Loaded += (s, e) =>
            {
                HookScroller();
                Replay(); // again after an unload (the timer stopped there)
            };
            Unloaded += (s, e) => UnhookScroller();
            _replayTimer.Tick += (s, e) =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                DrawReplay();
                _replayMs = clock.Elapsed.TotalMilliseconds;
                _maxReplayMs = Math.Max(_maxReplayMs, _replayMs);
                _replays++;
            };
        }

        // The replay of a call (the box under the mouse, or all with AnimateAll): drawn over the page,
        // a frame every 30 ms.
        readonly DrawingVisual _replay = new UnhitVisual();
        readonly System.Windows.Threading.DispatcherTimer _replayTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        // The boxes first (each a visual of its own), over them the lock arrows, the ring and the trail, then what
        // the mouse is on, then the replay.
        protected override int VisualChildrenCount => _boxVisuals.Count + 3 + _barOrder.Count;
        protected override Visual GetVisualChild(int index) => index >= _boxVisuals.Count + 3 ? _barOrder[index - _boxVisuals.Count - 3] :
            index < _boxVisuals.Count ? _boxVisuals[index] : (index - _boxVisuals.Count) switch { 0 => _topLayer, 1 => _hoverLayer, _ => _replay };

        // A visual WPF does not hit-test: the page finds its boxes, rows and buttons by their places itself. With the
        // page moving under the mouse (scrolling), WPF hit-tested the drawn content of every box on each frame, in
        // .NET: MariaDB after a long load, 91 boxes, 14 frames a second and a collection every 70 ms (30 without).
        sealed class UnhitVisual : DrawingVisual
        {
            protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) => null;
            protected override GeometryHitTestResult? HitTestCore(GeometryHitTestParameters hitTestParameters) => null;
        }

        // Each box drawn in a visual of its own: the render thread paints only the ones in view (one drawing of the
        // whole page was painted whole for every frame: MariaDB, all open, scrolled at 22 frames/s).
        readonly List<DrawingVisual> _boxVisuals = new List<DrawingVisual>();
        int _boxVisualsUsed;
        // Drawn over the boxes: the lock arrows, a link target's ring, a replay's trail.
        readonly DrawingVisual _topLayer = new UnhitVisual();

        DrawingVisual NextBoxVisual()
        {
            if (_boxVisualsUsed == _boxVisuals.Count)
            {
                var visual = new UnhitVisual();
                _boxVisuals.Add(visual);
                AddVisualChild(visual);
            }
            return _boxVisuals[_boxVisualsUsed++];
        }

        // What the mouse is on (the box's header and frame, a button, an underlined name or label): drawn over the
        // page in a layer of its own. The page is drawn without it, so a move of the mouse (also the page moving
        // under it while scrolling) redraws only this layer, not the page (MariaDB, all open: 50 to 200 ms a draw).
        readonly DrawingVisual _hoverLayer = new UnhitVisual();
        // Per hoverable thing of the last draw: whether the mouse is on it now, and how it looks then.
        readonly List<(Func<bool> On, Action<DrawingContext> Draw)> _hot = new List<(Func<bool>, Action<DrawingContext>)>();

        void DrawHover()
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            using (var dc = _hoverLayer.RenderOpen())
            {
                DrawSelection(dc); // under the hovered things (the names' underline over it)
                foreach (var (on, draw) in _hot)
                    if (on())
                        draw(dc);
                // The box of the thread under the mouse in the thread list: a grey outline. The selected row's box: the accent's.
                var selectedBox = FindSelected()?.Box ?? SelectedHeader();
                if (_linkedKind != null || selectedBox != null)
                    foreach (var b in _boxes)
                        if (!b.Hidden && b == selectedBox)
                            dc.DrawRoundedRectangle(null, LinkedPen, b.Area, 3, 3);
                        else if (!b.Hidden && _linkedKind != null && (b.Kind == _linkedKind || ThreadCallTree.WholeKind(b.Kind) == _linkedKind))
                            dc.DrawRoundedRectangle(null, Theme.Pen("HoverLine", 1.5), b.Area, 3, 3);
                if (_resizeOutline is Rect outline)
                    dc.DrawRoundedRectangle(null, ResizePen, outline, 3, 3); // a box being resized: its new size
                if (_move is Move moving)
                {
                    dc.DrawRoundedRectangle(null, ResizePen, moving.Outline, 3, 3); // a box being moved: with the mouse
                    if (moving.Slot is Slot slot) // where it goes in: a bar in the gap, across it between rows
                        dc.DrawRectangle(ResizePen.Brush, null, slot.NewRow ? new Rect(slot.Marker.X, slot.Marker.Y - 2, slot.Marker.Width, 4)
                            : new Rect(slot.Marker.X - 2, slot.Marker.Y, 4, slot.Marker.Height));
                }
            }
            HoverDrawMs += (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        static void Underline(DrawingContext dc, FormattedText text, Point at, Brush brush) =>
            dc.DrawLine(new Pen(brush, 1), new Point(at.X, at.Y + text.Baseline + 1.5), new Point(at.X + text.Width, at.Y + text.Baseline + 1.5));
        bool _animateAll, _indentOpened = true, _linesAtToggles = true;

        /// <summary>The call lines run from the [−] of a call up through its opened rows, like indent
        /// guides in source code (the rows indented per opened call), not in a strip left of the rows.</summary>
        public bool LinesAtToggles
        {
            get => _linesAtToggles;
            set
            {
                _linesAtToggles = value;
                Layout();
                InvalidateMeasure();
                InvalidateVisual();
                Replay();
            }
        }

        /// <summary>For snapshots: all calls opened, as after a click on each [+].</summary>
        public bool OpenAll
        {
            get => _openAll;
            set
            {
                if (_openAll != value)
                    _foldVersion++; // a kept box folded again (KeepBox)
                _openAll = value;
            }
        }
        bool _openAll;
        // Changed with the fold settings that are set without a layout (OpenAll, FoldFrames): a box kept from the last page
        // is folded again when it was folded with another.
        int _foldVersion;

        /// <summary>The rows of an opened call ([−]) a step right of it (nested: a step each).</summary>
        public bool IndentOpened
        {
            get => _indentOpened;
            set
            {
                _indentOpened = value;
                Layout();
                InvalidateMeasure();
                InvalidateVisual();
                Replay();
            }
        }

        /// <summary>The replay lights the rows on the stack (else only the line moves).</summary>

        /// <summary>The replay runs in all boxes at once (else in the box under the mouse).</summary>
        public bool AnimateAll { get => _animateAll; set { _animateAll = value; Replay(); } }

        // Per row the row it is called in: the nearest row below it one level lower (a box's frame i
        // is level i, a row at frame i of depth d level i + d). The line runs through every call of
        // code (not an OS call row: that one is above its frame, clear without a line), the library
        // frames too. A function making two or more calls: its calls a column right of its own (a
        // ring each); a stack of single calls stays in the column. Lines: the functions with two or
        // more calls (the text). Each row is a call of its own (a box is a call tree, a node a row):
        // rows of one node id were joined as one call path once (the split boxes' chains, one row per
        // OS call a call made), which since the tree boxes joined only different muted functions (all
        // of id 0) under one caller, the later ones hung from the first as its calls.
        void CallLines(Box b, int[]? callers = null)
        {
            int n = b.Rows.Count;
            var level = b.Rows.Select(r => r.Leaf == null ? r.Index : r.Index + r.Leaf.Depth).ToArray();
            b.CallerOf = new int[n];
            // The nearest row below it (later in the list) one level lower, in one pass from the end: the last row seen
            // at each level (a scan from each row was quadratic: a call tree of 5,000 rows took 15 s).
            var lastAt = new Dictionary<int, int>();
            for (int r = n - 1; r >= 0; r--)
            {
                b.CallerOf[r] = -1;
                if (callers != null)
                {
                    b.CallerOf[r] = callers[r];
                    continue;
                }
                if (lastAt.TryGetValue(level[r] - 1, out int up))
                    b.CallerOf[r] = up;
                lastAt[level[r]] = r;
            }
            bool Code(int r) => b.Rows[r].Leaf is not Leaf l || l.More > 0 || (l.Chain.Count > 0 ? l.Chain[0] : l.Node).Os == OsKind.None;
            b.Kids.Clear();
            b.Lines.Clear();
            b.Column = Enumerable.Repeat(-1, n).ToArray();
            b.RingColumn = Enumerable.Repeat(-1, n).ToArray();
            b.LineRoot = n - 1;
            b.Gutter = 0;
            if (n == 0 || b.Rows[n - 1].Leaf != null)
                return;
            for (int r = n - 1; r >= 0; r--) // bottom up: in order
            {
                int caller = b.CallerOf[r];
                if (caller < 0) // an OS call row too: a dot on the line, a stop of the replay
                    continue;
                if (!b.Kids.TryGetValue(caller, out var kids))
                    b.Kids[caller] = kids = new List<int>();
                kids.Add(r);
            }
            // A call's dot or ring on its caller's line; a call of a function with several calls that
            // makes calls itself: its line in the next column (a tick over to it).
            void Place(int r, int ring, int column)
            {
                b.RingColumn[r] = ring;
                b.Column[r] = column;
                if (!b.Kids.TryGetValue(r, out var kids))
                    return;
                int code = 0;
                for (int i = 0; i < kids.Count && code < 2; i++)
                    if (Code(kids[i]))
                        code++;
                if (code >= 2) // a function making two or more calls of code (collapsible)
                    b.Lines.Add((r, kids, column));
                foreach (int k in kids)
                    Place(k, column, kids.Count >= 2 && b.Kids.ContainsKey(k) ? column + 1 : column);
            }
            Place(b.LineRoot, 0, 0);
            if (b.Kids.Count > 0)
                b.Gutter = (b.Column.Max() + 1) * LineStep + 4;
        }

        // Expanded calls (box key | row's path of node ids); all others collapsed.
        readonly HashSet<string> _expanded = new HashSet<string>(StringComparer.Ordinal);
        // The frames the user folded (their keys end in FrameFold): a frame that calls something is open
        // until then, unlike a function with several calls (folded until opened, _expanded).
        readonly HashSet<string> _foldedFrames = new HashSet<string>(StringComparer.Ordinal);
        const string FrameFold = "#f";
        // A chain of calls (a step calling one function, then the next): folded until opened (every box
        // shown folded at first; the chains were open, a box showed its calls 1 to 5 levels deep). Its key ends in
        // FrameFold too; _chainKeys tells them from a box's frames (from the layout).
        readonly HashSet<string> _openedChains = new HashSet<string>(StringComparer.Ordinal);
        // A box's frames: folded until opened too (every box starts as its first row). Folded so, the boxes
        // it goes on to stay (where its threads are now); a frame folded by a click on its [−] (_foldedFrames) hides them.
        readonly HashSet<string> _openedFrames = new HashSet<string>(StringComparer.Ordinal);
        // Per row with a [+] / [−]: the keys of the rows with one below it (a fold folds them too: opened again, one level).
        string[] KeysBelow(string toggle, Box? box = null) => KeySetBelow(toggle, box).Keys;

        // For tests: every fold computed the old way too, the differences to %TEMP%\threadinsight-verify-folds.log (Collapse).
        static readonly bool s_verifyFolds = Environment.GetEnvironmentVariable("THREADINSIGHT_VERIFY_FOLDS") != null;
        // For tests: the nodes by path for the numbers alone compared with the page's (Show), to %TEMP%\threadinsight-verify-numbers.log.
        static readonly bool s_verifyNumbers = Environment.GetEnvironmentVariable("THREADINSIGHT_VERIFY_NUMBERS") != null;

        static readonly (string[] Keys, HashSet<string> Set) s_noKeys = (Array.Empty<string>(), new HashSet<string>());

        (string[] Keys, HashSet<string> Set) KeySetBelow(string toggle, Box? box = null)
        {
            foreach (var b in box != null ? new[] { box } : (IEnumerable<Box>)_boxes)
                if (b.KeysBelow(toggle) is { } below)
                    return below;
            return s_noKeys;
        }
        readonly HashSet<string> _chainKeys = new HashSet<string>(StringComparer.Ordinal);

        bool IsOpen(string key) => !key.EndsWith(FrameFold, StringComparison.Ordinal) ? _expanded.Contains(key)
            : _chainKeys.Contains(key) ? _openedChains.Contains(key) : _openedFrames.Contains(key);

        /// <summary>A row opened or folded (its toggle key: a function's calls, a chain, a frame); whether that changed it.</summary>
        bool SetOpen(string key, bool open)
        {
            if (!key.EndsWith(FrameFold, StringComparison.Ordinal))
                return open ? _expanded.Add(key) : _expanded.Remove(key);
            if (_chainKeys.Contains(key))
                return open ? _openedChains.Add(key) : _openedChains.Remove(key);
            if (open)
                _foldedFrames.Remove(key);
            return open ? _openedFrames.Add(key) : _openedFrames.Remove(key);
        }
        /// <summary>For tests: the frames of functions with this in their name are folded.</summary>
        public string? FoldFrames
        {
            get => _foldFrames;
            set
            {
                if (_foldFrames != value)
                    _foldVersion++;
                _foldFrames = value;
            }
        }
        string? _foldFrames;

        // What of a box is shown: a function making two or more calls (its dot on the line) collapsed
        // hides all it calls; a run of three or more library frames collapsed shows only its first
        // (asio's frames from a completion to the handler). Collapsed unless opened (a click on its
        // [+]). The threads in hidden rows are shown at the row they are hidden in, their endpoints too.
        // "  +22", and what a closed row's calls do that must be seen: "  +22 · starts ×4 of its own kind".
        // "+N": the rows opening it shows (its direct calls; "+8" with all rows below it counted read as
        // wrong under calls of "+5" and "+1"), and at the frame folding the boxes it goes on to, those boxes.
        static string MoreText(Box b, int row) =>
            $"  +{b.MoreCount[row]}" + (row < b.HiddenNote.Length && b.HiddenNote[row] is string note ? " · " + note : "");

        // The threads in the rows a shown row hides, and the loops on the shown rows (from all loops through the rows' slots):
        // made by Collapse, and again for a kept box (its threads and loop labels new, its rows as they were).
        static readonly List<ThreadNow> s_noThreads = new List<ThreadNow>(); // Inside of a row with none (never added to)

        static void InsideAndLoops(Box b)
        {
            var all = b.AllRows!;
            var slot = b.SlotOf;
            var shown = new bool[all.Count];
            foreach (int r in b.Shown)
                shown[r] = true;
            // A list only for the rows with threads inside (a list for every shown row, at every page, also of a kept box).
            var inside = b.Inside = new List<ThreadNow>[b.Shown.Length];
            for (int i = 0; i < inside.Length; i++)
                inside[i] = s_noThreads;
            List<ThreadNow> InsideOf(int at) => ReferenceEquals(inside[at], s_noThreads) ? inside[at] = new List<ThreadNow>() : inside[at];
            for (int r = 0; r < all.Count; r++)
                if (!shown[r] && (all[r].Leaf?.Threads ?? b.EndingAt[all[r].Index]) is { Count: > 0 } threads)
                    InsideOf(slot[r]).AddRange(threads);
            if (b.BoxesFoldedAt >= 0) // the threads in the boxes not shown: inside the folded frame
            {
                var folded = InsideOf(slot[b.BoxesFoldedAt]);
                folded.AddRange((b.AllChildren ?? b.Children).SelectMany(c => c.Threads).Where(t => !folded.Contains(t)).Distinct().ToList());
            }
            b.Loops.Clear();
            foreach (var (first, last, label, depth) in b.AllLoops!)
            {
                int f = slot[first], l = slot[last];
                if (!b.Loops.Any(x => x.First == Math.Min(f, l) && x.Last == Math.Max(f, l)))
                    b.Loops.Add((Math.Min(f, l), Math.Max(f, l), label, depth));
            }
        }

        // What Collapse needs of a box's rows that no fold changes: who calls whom, the rows in an order with each before the
        // rows it calls (a row's rows below it: the next BelowCount[r] in it), the library runs, which rows fold, their keys.
        // Made once per box built and kept with its rows (a kept box's rows are the same, their ids too): a click folded all
        // boxes anew from their rows, 0.65 s a click with Godot's main box (170,000 rows).
        sealed class FoldBase
        {
            public List<(int Index, Leaf? Leaf)> Rows = null!; // the AllRows it was made of
            public string BoxKey = "";
            public int ChildCount;
            public int[] Caller = null!, ChildAt = null!, Children = null!, Order = null!, Pos = null!, BelowCount = null!;
            public List<(int Caller, List<int> Calls, int Column)> Lines = null!;
            public bool[] Library = null!, FrameFold = null!;
            public Dictionary<int, List<int>?> Hides = null!; // per row with a [+] / [−]: all rows below it (null) or the rows listed
            public string?[] Keys = null!, ToggleKeys = null!; // made when asked
            public List<string> FrameFoldable = null!;
            public int[] Starts = null!;                       // the rows of a CreateThread ("starts of its own kind": set at a page)
            public int LibrariesVersion = -1;                  // LibHid: for _hiddenLibraries of this version
            public bool[] LibHid = null!;
            public int[] ShownBelow = null!;                   // per row: the rows below it not hidden with their library (LibHid's)
            public int[] Direct = null!;                       // per row: its calls as rows (through rows hidden with their library)
            public int LinksVersion = -1;                      // LinkCounts: for _linksAt of this version (a page)
            public int[] LinkCounts = null!;
        }
        int _librariesVersion;
        int _linksVersion; // _linksAt made anew (Show)

        // Per row its links' count (RowLinks), kept with the fold base until the next page: a click looked them up for each of
        // the 170,000 rows Godot's main box hides.
        int[] LinkCounts(Box b, FoldBase f)
        {
            if (f.LinksVersion == _linksVersion)
                return f.LinkCounts;
            var all = f.Rows;
            var counts = new int[all.Count];
            for (int r = 0; r < all.Count; r++)
                counts[r] = HasLinks(b, all[r].Index, all[r].Leaf) ? RowLinks(b, all[r].Index, all[r].Leaf).Count : 0;
            f.LinkCounts = counts;
            f.LinksVersion = _linksVersion;
            return counts;
        }

        // Whether a row has links (RowLinks), without making them: most rows have none.
        bool HasLinks(Box b, int index, Leaf? leaf)
        {
            if (_linksAt.Count == 0)
                return false;
            if (leaf == null)
                return _linksAt.ContainsKey((b.Kind, b.Frames[index].Id));
            if (leaf.More > 0)
                return false;
            foreach (var c in leaf.Chain)
                if (_linksAt.ContainsKey((b.Kind, c.Id)))
                    return true;
            return _linksAt.ContainsKey((b.Kind, leaf.Node.Id));
        }

        FoldBase MakeFoldBase(Box b)
        {
            var all = b.AllRows!;
            int n = all.Count;
            var f = new FoldBase { Rows = all, BoxKey = b.Key, ChildCount = b.AllChildren!.Count, Keys = new string?[n], ToggleKeys = new string?[n] };
            b.Rows.Clear();
            b.Rows.AddRange(all);
            using (Perf.Time("collapse: CallLines (all rows)"))
                CallLines(b);
            long partAt = Perf.Now;
            void Part(string name) // the time of each part (THREADINSIGHT_PERF)
            {
                Perf.AddTicks("collapse: " + name, Perf.Now - partAt);
                partAt = Perf.Now;
            }
            f.Lines = b.Lines.Select(l => (l.Caller, l.Calls.ToList(), l.Column)).ToList();
            var caller = f.Caller = b.CallerOf.ToArray();
            var kids = b.Kids; // as CallLines made them just now (only read here: no copy of each)
            var library = f.Library = new bool[n];
            for (int r = 0; r < n; r++)
                library[r] = all[r].Leaf is Leaf l ? l.More == 0 && (l.Chain.Count > 0 ? l.Chain[0] : l.Node) is var h && h.IsLibrary && h.Os == OsKind.None
                    : b.Frames[all[r].Index].IsLibrary;
            // The rows each row calls, the rows in an order with each before the rows it calls, and how many rows are below
            // each: "all rows below" without a list of them per row. Every row in the list of each row above it was
            // O(rows × depth), and so were the walks up from every hidden row to the one it is shown in: Godot's main
            // thread, 200,000 rows folded.
            var childAt = f.ChildAt = new int[n + 1];
            for (int r = 0; r < n; r++)
                if (caller[r] >= 0)
                    childAt[caller[r] + 1]++;
            for (int r = 0; r < n; r++)
                childAt[r + 1] += childAt[r];
            var children = f.Children = new int[childAt[n]];
            var filled = new int[n];
            for (int r = 0; r < n; r++)
                if (caller[r] >= 0)
                    children[childAt[caller[r]] + filled[caller[r]]++] = r;
            var order = new List<int>(n);
            var pending = new Stack<int>();
            for (int r = n - 1; r >= 0; r--)
                if (caller[r] < 0)
                    pending.Push(r);
            while (pending.Count > 0)
            {
                int r = pending.Pop();
                order.Add(r);
                for (int i = childAt[r + 1] - 1; i >= childAt[r]; i--)
                    pending.Push(children[i]);
            }
            f.Order = order.ToArray();
            f.Pos = new int[n];
            for (int i = 0; i < f.Order.Length; i++)
                f.Pos[f.Order[i]] = i;
            var belowCount = f.BelowCount = new int[n];
            for (int i = order.Count - 1; i >= 0; i--)
                if (caller[order[i]] >= 0)
                    belowCount[caller[order[i]]] += belowCount[order[i]] + 1;
            Part("below lists");
            var hides = f.Hides = new Dictionary<int, List<int>?>();
            foreach (var line in f.Lines)
                hides[line.Caller] = belowCount[line.Caller] > 0 ? null : new List<int>();
            // A run of library frames: from its first (lowest) one, each calling just the next.
            var inRun = new HashSet<int>();
            bool Code(int c) => all[c].Leaf is not Leaf l || l.More > 0 || (l.Chain.Count > 0 ? l.Chain[0] : l.Node).Os == OsKind.None;
            for (int r = n - 1; r >= 0; r--)
            {
                if (inRun.Contains(r) || hides.ContainsKey(r) || !library[r])
                    continue;
                var run = new List<int>();
                // Each calling just the next (its one call, of code).
                for (int x = r; kids.TryGetValue(x, out var all2) && all2.Count == 1 && Code(all2[0]) && library[all2[0]] && !hides.ContainsKey(all2[0]); x = all2[0])
                    run.Add(all2[0]);
                if (run.Count >= 2)
                {
                    hides[r] = run;
                    inRun.UnionWith(run);
                }
            }
            // Every other row that calls something folds too: a frame of the box (the next frame, rows,
            // or at its last frame the boxes it goes on to) and a step that calls one function (a
            // chain of steps, each calling the next: only the functions with several calls had a
            // [+]). Open until the user folds it. Folded, all it calls is gone: the rows called in
            // it, and for a frame the boxes the box goes on to (they are called from its last frame,
            // at or below any of its frames).
            Part("library runs");
            var frameFold = f.FrameFold = new bool[n];
            for (int r = 0; r < n; r++)
                if (!hides.ContainsKey(r)) // also inside a run of library frames (it folds as a whole at its first one)
                {
                    bool rows = belowCount[r] > 0;
                    if (rows || all[r].Leaf == null && f.ChildCount > 0 && all[r].Index == b.Frames.Count - 1)
                    {
                        hides[r] = rows ? null : new List<int>();
                        frameFold[r] = true;
                    }
                }
            f.FrameFoldable = Enumerable.Range(0, n).Where(r => frameFold[r]).Select(r => FoldToggleKeyOf(b, f, r)).ToList();
            f.Starts = Enumerable.Range(0, n).Where(r => all[r].Leaf?.Name == "CreateThread").ToArray();
            Part("frame folds");
            return f;
        }

        // A row's key (box key | its path of node ids), and with FrameFold for a frame or step that is open until folded.
        static string FoldKeyOf(Box b, FoldBase f, int r) => f.Keys[r] ??= KeyText(b, f, r, "");
        static string FoldToggleKeyOf(Box b, FoldBase f, int r) => f.ToggleKeys[r] ??= f.FrameFold[r] ? KeyText(b, f, r, FrameFold) : FoldKeyOf(b, f, r);

        // "tree:main|12/13>14:WaitForSingleObject" (+ FrameFold): made in one buffer, the key string the only allocation (a
        // key for each row with a [+] of every box built; the join and the concatenations made several strings a key).
        [ThreadStatic] static System.Text.StringBuilder? s_keyText;
        static string KeyText(Box b, FoldBase f, int r, string end)
        {
            var t = s_keyText ??= new System.Text.StringBuilder(256);
            t.Clear().Append(b.Key).Append('|');
            if (f.Rows[r].Leaf is Leaf l)
            {
                for (int i = 0; i < l.Chain.Count; i++)
                    (i > 0 ? t.Append('/') : t).Append(l.Chain[i].Id);
                t.Append('>').Append(l.Node.Id).Append(':').Append(l.Name);
            }
            else
                t.Append('f').Append(b.Frames[f.Rows[r].Index].Id);
            return t.Append(end).ToString();
        }

        // The rows hidden with their library (Libraries unchecked), kept with the fold base for the hidden libraries' version.
        bool[] LibraryHiddenRows(Box b, FoldBase f)
        {
            if (f.LibrariesVersion == _librariesVersion)
                return f.LibHid;
            var all = f.Rows;
            int n = all.Count;
            var caller = f.Caller;
            var libHid = new bool[n];
            if (_hiddenLibraries.Count > 0)
            {
                for (int r = 0; r < n; r++)
                    libHid[r] = RowHiddenByLibrary(b, all[r].Index, all[r].Leaf);
                // What a hidden library calls of other libraries (asio's std::function, allocator, error_code) is hidden with
                // it, down to the program's own functions and the OS calls: unchecking boost::asio showed hundreds of std rows
                // in its place instead of fewer.
                var inHidden = new bool[n];
                for (int r = 0; r < n; r++)
                    if (!libHid[r] && f.Library[r] && !(_searchInLibraries && RowNamed(b, all[r].Index, all[r].Leaf)))
                        for (int c = caller[r]; c >= 0; c = caller[c])
                        {
                            if (libHid[c])
                            {
                                inHidden[r] = true;
                                break;
                            }
                            if (!f.Library[c])
                                break;
                        }
                for (int r = 0; r < n; r++)
                    libHid[r] |= inHidden[r];
            }
            // The rows below each that are not hidden with their library (over the pre-order: a row's rows below it are the next
            // BelowCount in it): a row with none hides nothing a fold could show.
            var sums = new int[n + 1];
            for (int i = 0; i < n; i++)
                sums[i + 1] = sums[i] + (libHid[f.Order[i]] ? 0 : 1);
            f.ShownBelow = new int[n];
            for (int r = 0; r < n; r++)
                f.ShownBelow[r] = sums[f.Pos[r] + 1 + f.BelowCount[r]] - sums[f.Pos[r] + 1];
            // Its calls as rows ("+N", folded or open): the rows whose nearest row above not hidden with
            // its library is it; an OS call through a hidden library counted once per function (as Collapse merges them).
            var nearest = new int[n];
            var direct = new int[n];
            var osCalls = new HashSet<(int Row, string Function)>();
            foreach (int x in f.Order)
            {
                int c = caller[x];
                nearest[x] = c < 0 ? -1 : !libHid[c] ? c : nearest[c];
                if (libHid[x] || nearest[x] < 0)
                    continue;
                if (libHid[c] && all[x].Leaf is Leaf os && os.More == 0 && os.Node.Os != OsKind.None && !osCalls.Add((nearest[x], os.Node.Function)))
                    continue; // merged into the first of them
                direct[nearest[x]]++;
            }
            f.Direct = direct;
            f.LibHid = libHid;
            f.LibrariesVersion = _librariesVersion;
            return libHid;
        }

        // THREADINSIGHT_VERIFY_FOLDS: a kept fold base compared with one made anew from the same rows.
        void VerifyFoldBase(Box b, FoldBase f)
        {
            var keep = (b.Rows.ToList(), b.CallerOf, b.Kids.ToDictionary(k => k.Key, k => k.Value), b.Lines.ToList(), b.Column, b.RingColumn, b.LineRoot, b.Gutter);
            var fresh = MakeFoldBase(b);
            b.Rows.Clear();
            b.Rows.AddRange(keep.Item1);
            b.CallerOf = keep.CallerOf;
            b.Kids.Clear();
            foreach (var kv in keep.Item3)
                b.Kids[kv.Key] = kv.Value;
            b.Lines.Clear();
            b.Lines.AddRange(keep.Item4);
            (b.Column, b.RingColumn, b.LineRoot, b.Gutter) = (keep.Column, keep.RingColumn, keep.LineRoot, keep.Gutter);
            var diffs = new List<string>();
            void Same<T>(string what, IEnumerable<T> x, IEnumerable<T> y)
            {
                if (!x.SequenceEqual(y))
                    diffs.Add(what);
            }
            Same("caller", f.Caller, fresh.Caller);
            Same("order", f.Order, fresh.Order);
            Same("below", f.BelowCount, fresh.BelowCount);
            Same("library", f.Library, fresh.Library);
            Same("frame folds", f.FrameFold, fresh.FrameFold);
            Same("frame foldable", f.FrameFoldable, fresh.FrameFoldable);
            Same("starts", f.Starts, fresh.Starts);
            Same("library hidden", LibraryHiddenRows(b, f), LibraryHiddenRows(b, fresh)); // the kept one (its version) and one made anew
            Same("shown below", f.ShownBelow, fresh.ShownBelow);
            Same("direct", f.Direct, fresh.Direct);
            Same("hides", f.Hides.Select(kv => kv.Key + ":" + (kv.Value == null ? "all" : string.Join(",", kv.Value))),
                fresh.Hides.Select(kv => kv.Key + ":" + (kv.Value == null ? "all" : string.Join(",", kv.Value))));
            Same("lines", f.Lines.Select(l => l.Caller + ":" + l.Column + ":" + string.Join(",", l.Calls)), fresh.Lines.Select(l => l.Caller + ":" + l.Column + ":" + string.Join(",", l.Calls)));
            for (int r = 0; r < f.Rows.Count; r++)
                if (f.ToggleKeys[r] != null && f.ToggleKeys[r] != FoldToggleKeyOf(b, fresh, r))
                {
                    diffs.Add($"key of row {r}");
                    break;
                }
            System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "threadinsight-verify-folds.log"), $"{DateTime.Now:HH:mm:ss} {b.Kind}: fold base kept, " +
                (diffs.Count == 0 ? "same" : "DIFFERENT: " + string.Join("; ", diffs)) + Environment.NewLine);
        }

        // THREADINSIGHT_VERIFY_FOLDS: call lines kept from the fold base (Collapse, all rows shown) against the ones made anew.
        void VerifyCallLines(Box b, int[] callers)
        {
            var kept = (CallerOf: b.CallerOf, Kids: b.Kids.ToDictionary(k => k.Key, k => k.Value.ToList()),
                Lines: b.Lines.Select(l => (l.Caller, l.Calls.ToList(), l.Column)).ToList(), Column: b.Column, Ring: b.RingColumn, b.LineRoot, b.Gutter);
            CallLines(b, callers);
            var diffs = new List<string>();
            if (!kept.CallerOf.SequenceEqual(b.CallerOf))
                diffs.Add("callers");
            if (kept.Kids.Count != b.Kids.Count || kept.Kids.Any(kv => !b.Kids.TryGetValue(kv.Key, out var now) || !now.SequenceEqual(kv.Value)))
                diffs.Add("kids");
            if (kept.Lines.Count != b.Lines.Count || kept.Lines.Where((l, i) => l.Caller != b.Lines[i].Caller || l.Column != b.Lines[i].Column || !l.Item2.SequenceEqual(b.Lines[i].Calls)).Any())
                diffs.Add("lines");
            if (!kept.Column.SequenceEqual(b.Column) || !kept.Ring.SequenceEqual(b.RingColumn) || kept.LineRoot != b.LineRoot || kept.Gutter != b.Gutter)
                diffs.Add("columns");
            System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "threadinsight-verify-folds.log"), $"{DateTime.Now:HH:mm:ss} {b.Kind}: " +
                $"call lines kept ({b.Rows.Count} rows): " + (diffs.Count == 0 ? "same" : "DIFFERENT: " + string.Join(", ", diffs)) + Environment.NewLine);
        }

        void Collapse(Box b)
        {
            _replayVersion++; // the replay's visits and excerpts anew (rows moved or changed)
            b.AllRows ??= b.Rows.ToList();
            b.AllLoops ??= b.Loops.ToList();
            b.AllChildren ??= b.Children.ToList();
            var all = b.AllRows;
            int n = all.Count;
            var f = b.Fold;
            bool madeBase = false; // made now (not kept from an earlier fold)
            if (f == null || !ReferenceEquals(f.Rows, all) || f.BoxKey != b.Key || f.ChildCount != b.AllChildren.Count)
            {
                using (Perf.Time("collapse: fold base"))
                    f = b.Fold = MakeFoldBase(b);
                madeBase = true;
            }
            else
            {
                if (s_verifyFolds)
                    VerifyFoldBase(b, f);
                b.Rows.Clear();
                b.Rows.AddRange(all);
                b.CallerOf = f.Caller; // as made from all rows (replaced by the shown rows' at the end)
            }
            long partAt = Perf.Now;
            void Part(string name) // the time of each part (THREADINSIGHT_PERF)
            {
                Perf.AddTicks("collapse: " + name, Perf.Now - partAt);
                partAt = Perf.Now;
            }
            b.AllLines = f.Lines;
            var caller = f.Caller;
            var childAt = f.ChildAt;
            var children = f.Children;
            var order = f.Order;
            var belowCount = f.BelowCount;
            bool Library(int r) => f.Library[r];
            b.Foldable.Clear();
            string KeyOf(int r) => FoldKeyOf(b, f, r);
            var toggle = new int[n];
            // What a row with a [+] / [−] hides when folded: all rows below it (null), or the rows listed (a run of library
            // frames; none).
            var hides = f.Hides;
            // The rows a fold hides (in the rows' order when asked): made only for the rows that need them (a row's menu, the
            // checks).
            List<int> HiddenBy(int r, bool sorted)
            {
                if (hides[r] is List<int> listed)
                    return listed;
                var rows = new List<int>(belowCount[r]);
                var next = new Stack<int>();
                next.Push(r);
                while (next.Count > 0)
                {
                    int x = next.Pop();
                    for (int i = childAt[x]; i < childAt[x + 1]; i++)
                    {
                        rows.Add(children[i]);
                        next.Push(children[i]);
                    }
                }
                if (sorted)
                    rows.Sort();
                return rows;
            }
            int HiddenCount(int r) => hides[r]?.Count ?? belowCount[r];
            var frameFold = f.FrameFold;
            string ToggleKeyOf(int r) => FoldToggleKeyOf(b, f, r);
            b.FrameFoldable = f.FrameFoldable;
            var hidden = new bool[n];
            // A row hidden with its library (Libraries unchecked) has no [+] to open: it counts as open, or what it calls (the OS
            // calls and the program's own functions below a library call) stayed hidden until a search opened it.
            var libHid = LibraryHiddenRows(b, f);
            Part("library hidden");
            int boxesFoldedAt = -1; // the folded frame the boxes it goes on to are hidden at (the lowest)
            // A row all of whose calls are hidden with their library (Libraries unchecked): nothing a fold hides or opening shows,
            // no [+] (Godot: "+26" at a function, opened it showed nothing). Not a box's last frame with boxes it goes on to.
            bool NothingBelow(int r) => _hiddenLibraries.Count > 0 && !(all[r].Leaf == null && b.AllChildren.Count > 0 && all[r].Index == b.Frames.Count - 1) &&
                (hides[r] is List<int> listed ? listed.All(x => libHid[x]) : f.ShownBelow[r] == 0);
            int nothingBelow = 0;
            foreach (int r in hides.Keys)
            {
                if (NothingBelow(r))
                {
                    toggle[r] = 0;
                    nothingBelow++;
                }
                else if (frameFold[r])
                {
                    string frameKey = ToggleKeyOf(r);
                    bool chain = all[r].Leaf != null;
                    if (chain)
                        _chainKeys.Add(frameKey);
                    // Folded: the user folded it (a frame: with the boxes it goes on to), or not opened yet (a frame with rows
                    // above it, a chain). 3: open.
                    bool byUser = !chain && (_foldedFrames.Contains(frameKey) || FoldFrames != null && b.Frames[all[r].Index].Function.Contains(FoldFrames));
                    bool notOpened = !OpenAll && !libHid[r] && (chain ? !_openedChains.Contains(frameKey) : HiddenCount(r) > 0 && !_openedFrames.Contains(frameKey));
                    // A frame with no rows of its own above it (its calls are the boxes it goes on to): nothing to fold, no
                    // [−] (MariaDB's mysql_insert: a [−] that did nothing, since the boxes stay when a frame folds).
                    toggle[r] = byUser || notOpened ? 1 : !chain && HiddenCount(r) == 0 ? 0 : 3;
                    if (byUser && all[r].Leaf == null && b.AllChildren.Count > 0 && (boxesFoldedAt < 0 || all[r].Index < all[boxesFoldedAt].Index))
                        boxesFoldedAt = r;
                }
                else
                {
                    toggle[r] = OpenAll || libHid[r] || _expanded.Contains(KeyOf(r)) ? 2 : 1;
                    b.Foldable.Add(KeyOf(r));
                }
            }
            // Hidden by the folded rows, and by how many (a [+] opens one level: the rows hidden by it alone): below a folded
            // row that hides all below it (one pass, each row after its caller), and the rows a folded run lists.
            var underFolded = new int[n]; // folded rows above it that hide all below them
            foreach (int r in order)
            {
                int c = caller[r];
                if (c >= 0)
                    underFolded[r] = underFolded[c] + (toggle[c] == 1 && hides.TryGetValue(c, out var listed) && listed == null ? 1 : 0);
            }
            var foldedOver = (int[])underFolded.Clone();
            foreach (var kv in hides)
                if (toggle[kv.Key] == 1 && kv.Value != null)
                    foreach (int x in kv.Value)
                        foldedOver[x]++;
            for (int r = 0; r < n; r++)
                if (foldedOver[r] > 0)
                    hidden[r] = true;
            Part("toggles");
            // THREADINSIGHT_VERIFY_FOLDS: the same the old way (a list of all rows below each row), differences to a log.
            List<string>? verify = s_verifyFolds ? new List<string>() : null;
            Dictionary<int, List<int>>? oldBelow = null;
            List<int> OldHides(int r) => hides[r] ?? (oldBelow!.TryGetValue(r, out var l) ? l : new List<int>());
            void Mismatch(string what)
            {
                if (verify!.Count < 20)
                    verify.Add(what);
            }
            if (verify != null)
            {
                oldBelow = new Dictionary<int, List<int>>();
                for (int r = 0; r < n; r++)
                    for (int c = caller[r]; c >= 0; c = caller[c])
                    {
                        if (!oldBelow.TryGetValue(c, out var list))
                            oldBelow[c] = list = new List<int>();
                        list.Add(r);
                    }
                if (order.Length != n)
                    Mismatch($"order: {order.Length} of {n} rows");
                var oldHidden = new bool[n];
                var oldOver = new int[n];
                foreach (int r in hides.Keys)
                {
                    var rows = OldHides(r);
                    var made = HiddenBy(r, true);
                    if (!rows.SequenceEqual(made))
                        Mismatch($"rows below row {r}: {rows.Count} the old way, {made.Count} now");
                    if (toggle[r] == 1)
                        foreach (int x in rows)
                        {
                            oldHidden[x] = true;
                            oldOver[x]++;
                        }
                }
                for (int r = 0; r < n; r++)
                    if (oldHidden[r] != hidden[r] || oldOver[r] != foldedOver[r])
                        Mismatch($"row {r}: hidden {oldHidden[r]}/{hidden[r]}, folded over {oldOver[r]}/{foldedOver[r]}");
            }
            // The rows of a hidden library's functions: gone, what they call under the row that called
            // them. Not the box's first frame (its name), nor a row with an OS call (where a wait is).
            // Asked for one row at a time (the menus of the rows shown, at every redraw; a click on a [+] / [−]): made then and
            // kept until the next layout, the keys' rows once. Made for every row at every layout, it took 60 % of the
            // layout's time with Godot's main thread (200,000 rows; a key for each row with a [+] below each such
            // row); made at every redraw (not kept), the drawing took 300 ms instead of 20.
            Dictionary<string, int>? rowOfKey = null;
            var keysBelow = new Dictionary<string, (string[], HashSet<string>)>(StringComparer.Ordinal);
            b.KeysBelow = key =>
            {
                if (keysBelow.TryGetValue(key, out var made))
                    return made;
                if (rowOfKey == null)
                {
                    rowOfKey = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (int r in hides.Keys)
                        rowOfKey[ToggleKeyOf(r)] = r;
                }
                if (!rowOfKey.TryGetValue(key, out int row))
                    return null;
                var keys = HiddenBy(row, true).Where(hides.ContainsKey).Select(ToggleKeyOf).ToArray();
                return keysBelow[key] = (keys, new HashSet<string>(keys, StringComparer.Ordinal));
            };
            Part("keys below");
            var libraryHidden = new bool[n];
            if (_hiddenLibraries.Count > 0)
                for (int r = 0; r < n; r++)
                {
                    if (libHid[r])
                        hidden[r] = libraryHidden[r] = true;
                }
            b.Children.Clear();
            void HideAll(Box c)
            {
                c.Hidden = true;
                foreach (var k in c.AllChildren ?? c.Children)
                    HideAll(k);
            }
            // The boxes below it where no thread has been for IdleSeconds (also in all boxes below them): left out,
            // counted on its chip ("▸ 9 idle boxes"), shown when it is opened or with Show idle boxes. After a load
            // (MariaDB, 50 clients) 67 of 77 boxes were places threads had passed minutes before.
            b.IdleCount = 0;
            b.IdleThreads = 0;
            b.CardBelow = 0;
            b.TreeBoxes = b.Root == b ? b.AllChildren.Sum(CountBoxes) : 0;
            if (boxesFoldedAt < 0 && b.Root == b && IsCard(b))
            {
                // A card: the tree below it left out, where its threads are now on the card (Layout).
                b.CardBelow = b.TreeBoxes;
                foreach (var c in b.AllChildren)
                    HideAll(c);
            }
            else if (boxesFoldedAt < 0)
            {
                bool open = ShowIdle || _idleOpen.Contains(b.Key);
                foreach (var c in b.AllChildren)
                    if (IdleTree(c))
                    {
                        b.IdleCount += CountBoxes(c);
                        b.IdleThreads += WaitingIn(c);
                        if (open)
                            b.Children.Add(c);
                        else
                            HideAll(c);
                    }
                    else
                        b.Children.Add(c);
            }
            else
                foreach (var c in b.AllChildren)
                    HideAll(c);
            // The same OS call reached through a hidden library from several places (asio's EnterCriticalSection, 20 rows
            // under LineClient::run): one row under the shown caller, the counts added up.
            var mergedInto = new Dictionary<int, int>();
            var mergedOf = new Dictionary<int, List<int>>();
            if (_hiddenLibraries.Count > 0)
            {
                var first = new Dictionary<(int Caller, string Function), int>();
                for (int r = n - 1; r >= 0; r--) // the program's order: the first call is the row kept
                {
                    if (hidden[r] || all[r].Leaf is not Leaf osLeaf || osLeaf.More > 0 || osLeaf.Node.Os == OsKind.None || caller[r] < 0 || !libraryHidden[caller[r]])
                        continue;
                    int c = caller[r];
                    while (c >= 0 && hidden[c])
                        c = caller[c];
                    var key = (c, osLeaf.Node.Function);
                    if (!first.TryGetValue(key, out int kept))
                    {
                        first[key] = r;
                        continue;
                    }
                    hidden[r] = true;
                    mergedInto[r] = kept;
                    if (!mergedOf.TryGetValue(kept, out var list))
                        mergedOf[kept] = list = new List<int>();
                    list.Add(r);
                }
            }
            Part("children, merges");
            var visible = new List<int>(n);
            for (int r = 0; r < n; r++)
                if (!hidden[r])
                    visible.Add(r);
            // The nearest row above each that is shown (-1: none), one pass (each row after its caller).
            var shownAbove = new int[n];
            foreach (int r in order)
            {
                int c = caller[r];
                shownAbove[r] = c < 0 ? -1 : !hidden[c] ? c : shownAbove[c];
            }
            var slot = Enumerable.Repeat(-1, n).ToArray();
            for (int i = 0; i < visible.Count; i++)
                slot[visible[i]] = i;
            foreach (var kv in mergedInto)
                slot[kv.Key] = slot[kv.Value]; // a merged row's threads and links: at the row it is merged into
            for (int r = 0; r < n; r++)
                if (slot[r] < 0)
                    slot[r] = shownAbove[r] >= 0 ? slot[shownAbove[r]] : 0;
            b.SlotOf = slot;
            b.Shown = visible.ToArray();
            b.FoldVersion = _foldVersion;
            b.MergedRows = visible.Select(r => mergedOf.TryGetValue(r, out var list) ? list : null).ToArray();
            b.Rows.Clear();
            b.Rows.AddRange(visible.Select(r => all[r]));
            b.Toggle = visible.Select(r => toggle[r]).ToArray();
            b.ToggleKey = visible.Select(ToggleKeyOf).ToArray();
            // Of the folded rows shown: what each hides, counted over the rows' pre-order (a row's rows below it: the next
            // BelowCount in it), the rows a run lists one by one. A list of the rows below each folded row shown took most of
            // a click's fold with Godot's main box folded (its first row hides 170,000).
            int[] Sums(Func<int, int> of)
            {
                var sums = new int[n + 1];
                for (int i = 0; i < n; i++)
                    sums[i + 1] = sums[i] + of(order[i]);
                return sums;
            }
            bool anyFolded = visible.Any(r => toggle[r] == 1);
            int[]? hiddenSums = anyFolded ? Sums(x => hidden[x] && !libHid[x] ? 1 : 0) : null;
            int[]? addSums = anyFolded ? Sums(x => foldedOver[x] == 1 && !libraryHidden[x] ? 1 : 0) : null;
            int InFold(int r, int[] sums, Func<int, bool> of) => hides[r] is List<int> listed ? listed.Count(of)
                : sums[f.Pos[r] + 1 + belowCount[r]] - sums[f.Pos[r] + 1];
            bool Below(int r, int x) => hides[r] is List<int> listed ? listed.Contains(x) : f.Pos[x] > f.Pos[r] && f.Pos[x] <= f.Pos[r] + belowCount[r];
            // "+N": the rows it hides that opening can show (not the ones hidden with their library: "+26" and nothing opened).
            b.HiddenIn = visible.Select(r => toggle[r] == 1 ? InFold(r, hiddenSums!, x => hidden[x] && !libHid[x]) + (r == boxesFoldedAt ? b.AllChildren.Count : 0) : 0).ToArray();
            b.OpenAdds = visible.Select(r => toggle[r] == 1 ? InFold(r, addSums!, x => foldedOver[x] == 1 && !libraryHidden[x]) : 0).ToArray();
            // "+N" at every row with a [+] or [−]: its calls (a run of library frames: the frames it lists), and at the frame
            // folding the boxes it goes on to, those boxes.
            b.MoreCount = visible.Select(r => toggle[r] == 0 ? 0 : (hides[r] is List<int> run && run.Count > 0 ? run.Count(x => !libHid[x]) : f.Direct[r])
                + (r == boxesFoldedAt ? b.AllChildren.Count : 0)).ToArray();
            // The links to other threads in what a folded row hides (its rows; at the frame that folds the
            // boxes, theirs too): "⇄ 3" at it, as on the All threads page.
            int LinksOf(Box x, IEnumerable<(int Index, Leaf? Leaf)> rows) => rows.Sum(r => RowLinks(x, r.Index, r.Leaf).Count);
            int LinksBelow(Box x) => (x.AllChildren ?? x.Children).Sum(c => LinksOf(c, c.AllRows ?? c.Rows) + LinksBelow(c));
            var linkCounts = _linksAt.Count > 0 && anyFolded ? LinkCounts(b, f) : null;
            int[]? linkSums = linkCounts != null ? Sums(x => hidden[x] ? linkCounts[x] : 0) : null;
            int LinksHidden(int r) => hides[r] is List<int> runRows ? LinksOf(b, runRows.Where(x => hidden[x]).Select(x => all[x]))
                : linkSums![f.Pos[r] + 1 + belowCount[r]] - linkSums[f.Pos[r] + 1];
            b.LinksIn = linkSums == null ? new int[visible.Count] : visible.Select(r => toggle[r] != 1 ? 0 : LinksHidden(r) + (r == boxesFoldedAt ? LinksBelow(b) : 0)).ToArray();
            // A thread start of its own kind among them: said at the closed row (starts are always shown).
            // The first row's (in the rows' order: the smallest) of the rows of a CreateThread.
            string? NoteIn(int r)
            {
                foreach (int x in f.Starts)
                    if (hidden[x] && all[x].Leaf?.SelfStart != null && Below(r, x))
                        return all[x].Leaf!.SelfStart;
                return null;
            }
            b.HiddenNote = visible.Select(r => toggle[r] == 1 ? NoteIn(r) : null).ToArray();
            Part("slots, rows, counts, links");
            b.BoxesFoldedAt = boxesFoldedAt;
            InsideAndLoops(b);
            var callers = visible.Select(r => shownAbove[r] >= 0 ? slot[shownAbove[r]] : -1).ToArray();
            if (verify != null)
            {
                for (int r = 0; r < n; r++)
                {
                    int c = caller[r];
                    while (c >= 0 && hidden[c])
                        c = caller[c];
                    if (!mergedInto.ContainsKey(r) && hidden[r] && slot[r] != (c >= 0 ? slot[c] : 0))
                        Mismatch($"slot of row {r}: {(c >= 0 ? slot[c] : 0)} the old way, {slot[r]} now");
                }
                for (int i = 0; i < visible.Count; i++)
                {
                    int r = visible[i], c = caller[r];
                    while (c >= 0 && hidden[c])
                        c = caller[c];
                    if (callers[i] != (c >= 0 ? slot[c] : -1))
                        Mismatch($"caller of shown row {i}: {(c >= 0 ? slot[c] : -1)} the old way, {callers[i]} now");
                    if (toggle[r] != 1)
                        continue;
                    var rows = OldHides(r);
                    if (b.HiddenIn[i] > 0 && b.OpenAdds[i] == 0 && r != boxesFoldedAt)
                        Mismatch($"shown row {i}: +{b.HiddenIn[i]}, opened it shows nothing");
                    if (b.HiddenIn[i] != rows.Count(x => hidden[x] && !libHid[x]) + (r == boxesFoldedAt ? b.AllChildren.Count : 0))
                        Mismatch($"hidden in shown row {i}");
                    if (b.OpenAdds[i] != rows.Count(x => foldedOver[x] == 1 && !libraryHidden[x]))
                        Mismatch($"open adds of shown row {i}");
                    if (_linksAt.Count > 0 && b.LinksIn[i] != LinksOf(b, rows.Where(x => hidden[x]).Select(x => all[x])) + (r == boxesFoldedAt ? LinksBelow(b) : 0))
                        Mismatch($"links in shown row {i}");
                    if (b.HiddenNote[i] != rows.Where(x => hidden[x]).Select(x => all[x].Leaf?.SelfStart).FirstOrDefault(x => x != null))
                        Mismatch($"note of shown row {i}");
                }
                // An open row's "+N": the rows shown right below it (their shown caller is it).
                var shownCalls = new int[visible.Count];
                foreach (int c in callers)
                    if (c >= 0)
                        shownCalls[c]++;
                for (int i = 0; i < visible.Count; i++)
                    if ((toggle[visible[i]] == 2 || toggle[visible[i]] == 3) && !(hides[visible[i]] is List<int> run && run.Count > 0) && b.MoreCount[i] != shownCalls[i])
                        Mismatch($"open row {i}: +{b.MoreCount[i]}, {shownCalls[i]} rows shown below it");
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "threadinsight-verify-folds.log"), $"{DateTime.Now:HH:mm:ss} {b.Kind}: {n} rows, " +
                    $"{visible.Count} shown, {hides.Count} folds ({nothingBelow} with only library rows below: no [+]): " + (verify.Count == 0 ? "same" : "DIFFERENT: " + string.Join("; ", verify)) + Environment.NewLine);
            }
            Part("inside, loops, callers");
            // All rows shown (all open) of a fold base made just now: the shown rows' call lines are the ones it made from all
            // rows (the same rows, the same callers), kept (90 ms a page with all rows open).
            bool linesMade = madeBase && visible.Count == n;
            if (!linesMade)
                using (Perf.Time("collapse: CallLines (visible rows)"))
                    CallLines(b, callers);
            else if (s_verifyFolds)
                VerifyCallLines(b, callers);
            partAt = Perf.Now;
            b.ToggleRoom = b.Toggle.Any(t => t != 0) ? 14 : 0;
            // Per row the opened calls it is in (its callers with [−]): a step right each (IndentOpened).
            // Also below a frame or step that calls one function (open until folded), when it is the
            // program's own: its calls nest like code. Not below a library function of that kind (a
            // run of wrappers, each calling the next, stays one block: a dozen levels were a
            // staircase out of the box). One pass, each row after its caller.
            var nestOf = new int[n];
            foreach (int r in order)
                if (caller[r] is int c && c >= 0)
                    nestOf[r] = nestOf[c] + (!libraryHidden[c] && (toggle[c] == 2 || toggle[c] == 3 && !Library(c)) ? 1 : 0);
            b.Nest = visible.Select(r => _indentOpened || _linesAtToggles ? nestOf[r] : 0).ToArray();
            if (verify != null) // THREADINSIGHT_VERIFY_FOLDS: the nesting the old way too (a walk up from each shown row)
            {
                int wrong = 0;
                foreach (int r in visible)
                {
                    int nest = 0;
                    for (int c = caller[r]; c >= 0; c = caller[c])
                        if (!libraryHidden[c] && (toggle[c] == 2 || toggle[c] == 3 && !Library(c)))
                            nest++;
                    if (nest != nestOf[r])
                        wrong++;
                }
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "threadinsight-verify-folds.log"), $"{DateTime.Now:HH:mm:ss} {b.Kind}: nesting " +
                    (wrong == 0 ? "same" : $"DIFFERENT in {wrong} rows") + Environment.NewLine);
            }
            // Lines at the [+]: a row's dot and its calls' line at its own [+] (its nesting); no strip.
            if (_linesAtToggles)
            {
                for (int r = 0; r < b.Rows.Count; r++)
                    if (b.Column[r] >= 0)
                        b.Column[r] = b.Nest[r];
                // Like indent guides in code: a caller's line runs down its opened block to its last call, no
                // ticks: the indentation tells whose calls they are. A call's dot or ring is a stop ON its
                // caller's line; a row with a [+]/[−]
                // of its own has that square as its mark. (After all the columns are set: the caller's.)
                for (int r = 0; r < b.Rows.Count; r++)
                    if (b.Column[r] >= 0)
                    {
                        int up = b.CallerOf[r];
                        bool ownToggle = r < b.Toggle.Length && b.Toggle[r] != 0;
                        b.RingColumn[r] = !ownToggle && up >= 0 && b.Column[up] >= 0 ? b.Column[up] : b.Column[r];
                    }
                b.Gutter = 0;
                if (b.Kids.Count > 0)
                    b.ToggleRoom = 14; // the column of the [+]: the line's place also where there is none

            }
            Part("nest, columns");
        }

        double LineX(Box b, int column) => _linesAtToggles
            ? b.Area.X + b.Indent - b.ScrollX + TextPad + 12 + column * OpenIndent + 4.5 // the middle of the [+] at that nesting
            : b.Area.X + b.Indent - b.ScrollX + TextPad + 3 + column * LineStep;
        double RowY(Box b, int row) => RowTop(b, row) + RowHeight / 2;

        // A box's rows from top to bottom as source code reads (the first frame on top, what it calls
        // below it), or as a stack grows (the deepest on top): only where a row is drawn; the rows'
        // order in the lists stays the stack's.
        static bool s_topDown = true;
        static double RowTop(Box b, int row) => FramesTop(b) + (s_topDown ? b.Rows.Count - 1 - row : row) * RowHeight - b.ScrollY;

        // The rows of a box that may be drawn: near the window and, scrolling, in its rows' area (a range: a row's top is
        // linear in the row; a row each side to spare, the exact test is the drawing's). Every row looked at for each box at
        // every draw was most of a draw with Godot's rows all open (155,000).
        (int First, int Last) DrawnRows(Box b)
        {
            int n = b.Rows.Count;
            double lo = double.NegativeInfinity, hi = double.PositiveInfinity; // the rows' tops that may be drawn
            if (!double.IsNaN(_drawnTop))
            {
                lo = _drawnTop - RowHeight;
                hi = _drawnBottom;
            }
            if (b.Scrolls && !DrawAll)
            {
                lo = Math.Max(lo, FramesTop(b) - RowHeight);
                hi = Math.Min(hi, RowsBottom(b));
            }
            double top0 = FramesTop(b) - b.ScrollY; // the top of the row drawn first (top down: the last one)
            double from = double.IsNegativeInfinity(lo) ? 0 : Math.Floor((lo - top0) / RowHeight) - 1;
            double to = double.IsPositiveInfinity(hi) ? n - 1 : Math.Ceiling((hi - top0) / RowHeight) + 1;
            int kFrom = (int)Math.Max(0, Math.Min(n, from)), kTo = (int)Math.Max(-1, Math.Min(n - 1, to));
            if (kFrom > kTo)
                return (0, -1);
            return s_topDown ? (n - 1 - kTo, n - 1 - kFrom) : (kFrom, kTo);
        }

        // The rows' area of a box (a scrolling box's: as high as it shows), its bottom.
        // A box of the start size with fewer rows: its rows' area down to its bottom (the bar to scroll sideways at its bottom,
        // not under its last row).
        static double RowsBottom(Box b) => FramesTop(b) + RowsShown(b);
        static Rect RowsArea(Box b) => new Rect(b.Area.X, FramesTop(b) - 1, b.Area.Width, Math.Max(0, RowsBottom(b) - FramesTop(b) + 1));

        // Where a row is, kept inside its box's rows (a row scrolled out of a scrolling box: at its top or bottom edge): the
        // lock arrows, the endpoint arrows.
        static double ShownY(Box b, double y) => b.Scrolls ? Math.Max(FramesTop(b), Math.Min(RowsBottom(b) - RowHeight, y)) : y;

        static double MaxScroll(Box b) => b.Scrolls ? Math.Max(0, b.RowsHeight - b.RowsView) : 0;
        const int ScrollLoopColumns = 1; // two were still 100 px of labels ("×12–14") in Godot's main box

        // A scrolling box's scroll bar (a WPF ScrollBar over its right edge, beside its rows): the room it takes, and the
        // rows' right edge left of it.
        static double BarRoom => SystemParameters.VerticalScrollBarWidth + 1;
        static double RowsRight(Box b) => b.Area.Right - (b.Scrolls ? BarRoom : 0);

        // A box scrolled sideways: its bar under its rows (the room it takes), what is below them (a card's lines, its
        // chips) under the bar; the part of its rows that scrolls (right of the loop arrows, left of the count column),
        // and how far.
        static double HBarRoom => SystemParameters.HorizontalScrollBarHeight + 1;
        static double BelowRows(Box b) => RowsBottom(b) + (b.ScrollsX ? HBarRoom : 0);
        double TreeRight(Box b) => RowsRight(b) - TextPad - CountColumns + WaitGap / 2;
        Rect TreeArea(Box b)
        {
            var rows = RowsArea(b);
            double left = b.Area.X + b.Indent + 1;
            return new Rect(left, rows.Top, Math.Max(0, TreeRight(b) - left), rows.Height);
        }
        // What of an area is in the part that scrolls sideways (a [+], a chip; scrolled out: nothing to click).
        Rect InTree(Box b, Rect r) => b.ScrollsX ? Rect.Intersect(r, TreeArea(b)) : r;

        // The box's rows scrolled sideways to x (clamped); drawn again.
        void ScrollBoxX(Box b, double x)
        {
            x = Math.Max(0, Math.Min(b.ExtraX, Math.Round(x)));
            if (x == b.ScrollX)
                return;
            b.ScrollX = x;
            _boxScrollX[b.Key] = x;
            SetBar(b);
            InvalidateVisual();
            if (_replayTimer.IsEnabled)
                Replay(); // the call lines moved
            BoxScrolled?.Invoke(this, EventArgs.Empty);
        }
        readonly Dictionary<string, double> _boxScrollX = new Dictionary<string, double>(StringComparer.Ordinal);

        // The scroll positions of the boxes, by key: kept when the boxes are built anew (every page).
        readonly Dictionary<string, double> _boxScroll = new Dictionary<string, double>(StringComparer.Ordinal);
        double _boxLimitFor; // the window height the boxes' heights were limited for

        // The box's rows scrolled to y (clamped); drawn again.
        void ScrollBox(Box b, double y)
        {
            // Whole rows: no row half in the box (its click areas would reach out of it).
            y = Math.Max(0, Math.Min(MaxScroll(b), Math.Round(y / RowHeight) * RowHeight));
            if (y == b.ScrollY)
                return;
            b.ScrollY = y;
            _boxScroll[b.Key] = y;
            SetBar(b); // its bar where its rows are (also when the wheel or a search scrolled them)
            if (_flash?.Box == b)
                _flash = null; // its ring was where the row was
            InvalidateVisual();
            if (_replayTimer.IsEnabled)
                Replay(); // the rows moved
            BoxScrolled?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>A box's rows were scrolled (as the page scrolled: the window holds its updates meanwhile).</summary>
        public event EventHandler? BoxScrolled;

        // A row of a scrolling box scrolled into its rows' area (a search match, a link's target).
        void ShowRowInBox(Box b, int row)
        {
            if (b.ScrollsX && row >= 0 && row < b.Nest.Length)
            {
                // Its name's start in the part that scrolls sideways (not under the loop arrows, room for the name after it).
                // In a narrow box: at least 130 px of the name.
                double nest = b.Nest[row] * OpenIndent, view = TreeArea(b).Width;
                double names = Math.Max(0, view - b.Gutter - b.ToggleRoom - TextPad - 12 - 130);
                double most = Math.Min(view / 2, names);
                if (nest < b.ScrollX || nest - b.ScrollX > most)
                    ScrollBoxX(b, nest - Math.Min(2 * OpenIndent, most));
            }
            if (!b.Scrolls)
                return;
            double top = RowTop(b, row) + b.ScrollY - FramesTop(b); // in its rows, unscrolled
            if (top < b.ScrollY)
                ScrollBox(b, top - 2 * RowHeight);
            else if (top + RowHeight > b.ScrollY + b.RowsView)
                ScrollBox(b, top + 3 * RowHeight - b.RowsView);
        }

        // The height a box may have before its rows scroll: the window's (no window: not limited).
        double? BoxLimit()
        {
            double window = _scroller?.ViewportHeight ?? 0;
            _boxLimitFor = window;
            // Two thirds of the window (smaller boxes, more scrolling, more of the page in view).
            return window > 0 ? Math.Max(300, Math.Floor((window - 2 * Pad) * 2 / 3)) : (double?)null;
        }

        /// <summary>The rows of a box in the program's order from top to bottom (not the deepest frame on top).</summary>
        public bool TopDown
        {
            get => s_topDown;
            set
            {
                s_topDown = value;
                Layout();
                InvalidateMeasure();
                InvalidateVisual();
                Replay();
            }
        }

        // A call's piece of the line: up its caller's column to its row (to `to` while moving), then
        // over to its own column.
        void DrawLink(DrawingContext dc, Pen pen, Box b, int call, double to, bool over)
        {
            int caller = b.CallerOf[call];
            double x = LineX(b, b.Column[caller]), from = RowY(b, caller);
            dc.DrawLine(pen, new Point(x, from), new Point(x, to));
            if (over && !_linesAtToggles && b.Column[call] != b.Column[caller])
                dc.DrawLine(pen, new Point(x, to), new Point(LineX(b, b.Column[call]), to));
        }

        // Static: the line through the calls; a dot at each row on it, a ring at the calls of a function
        // making several.
        void DrawCallLines(DrawingContext dc, Box b)
        {
            if (b.Kids.Count == 0)
                return; // no call of code: no line, no dot
            // Only through rows called lately (10 s): a line through a frame entered 11 minutes ago
            // looked like calls going on there. Where the thread is now, the bar at the left tells.
            long linesAt = Perf.Now;
            var recent = RecentRows(b);
            Perf.AddTicks("draw: call lines: recent rows", Perf.Now - linesAt);
            // Only what touches the rows drawn (near the window), and whether a row is called by another one, looked up
            // in an array: asked of every list of calls for every row, all rows opened (Godot, 100,000 rows) took seconds
            // a draw, and scrolling came seconds late.
            bool Near(double top, double bottom) => double.IsNaN(_drawnTop) || bottom + RowHeight >= _drawnTop && top - RowHeight <= _drawnBottom;
            var called = new bool[b.Rows.Count];
            foreach (var kids in b.Kids)
                foreach (int k in kids.Value)
                {
                    if (k < called.Length)
                        called[k] = true;
                    if (Near(Math.Min(RowY(b, b.CallerOf[k]), RowY(b, k)), Math.Max(RowY(b, b.CallerOf[k]), RowY(b, k))) && recent(k))
                        DrawLink(dc, CallPen, b, k, RowY(b, k), true);
                }
            // Each line starts with a dot, unless at its own ring; not with the lines at the [+] (a [+] / [-] is
            // its start, else the row's own stop on its caller's line is its mark: no second one).
            foreach (int r in b.Kids.Keys)
                if (!_linesAtToggles && b.Column[r] >= 0 && b.Column[r] != b.RingColumn[r] && Near(RowY(b, r), RowY(b, r)) && recent(r))
                    dc.DrawEllipse(CallBrush, null, new Point(LineX(b, b.Column[r]), RowY(b, r)), 2.5, 2.5);
            var (firstDrawn, lastDrawn) = DrawnRows(b);
            for (int r = firstDrawn; r <= lastDrawn; r++)
            {
                if (!Near(RowY(b, r), RowY(b, r)) || b.Column[r] < 0 || r != b.LineRoot && !called[r] && !b.Kids.ContainsKey(r) || !recent(r))
                    continue;
                if (_linesAtToggles && r < b.Toggle.Length && b.Toggle[r] != 0 && b.RingColumn[r] == b.Column[r])
                    continue; // its [+] is the dot
                var at = new Point(LineX(b, b.RingColumn[r]), RowY(b, r));
                bool ring = b.CallerOf[r] >= 0 && b.Kids.TryGetValue(b.CallerOf[r], out var siblings) && siblings.Count >= 2;
                if (ring)
                    dc.DrawEllipse(BoxFill, CallDotPen, at, 3, 3);
                else
                    dc.DrawEllipse(CallBrush, null, at, 2, 2);
            }
        }

        const double RecentMs = 10_000;

        // Per row: called within the last 10 s, or threads in it now. Worked out when a row is asked (the rows near the
        // window), kept until the numbers or the rows change: made for every row whenever the numbers changed, it took
        // 140 ms of each draw with Godot's rows all open (155,000).
        Func<int, bool> RecentRows(Box b)
        {
            if (b.Recent == null || b.Recent.Length != b.Rows.Count)
                b.Recent = new sbyte[b.Rows.Count];
            else if (!ReferenceEquals(b.RecentOf, _current) || b.RecentVersion != _replayVersion)
                Array.Clear(b.Recent, 0, b.Recent.Length);
            b.RecentOf = _current;
            b.RecentVersion = _replayVersion;
            var known = b.Recent;
            return r =>
            {
                if (known[r] == 0)
                    known[r] = IsRecent(b, r) ? (sbyte)1 : (sbyte)-1;
                return known[r] > 0;
            };
        }

        bool IsRecent(Box b, int row)
        {
            var (index, leaf) = b.Rows[row];
            if ((leaf?.Threads ?? b.EndingAt[index]).Count > 0)
                return true;
            double ago = Current(b, leaf?.Node ?? b.Frames[index]).LastAgoMs;
            return !double.IsNaN(ago) && ago < RecentMs;
        }

        // The replay of a call: only the part of a box in the window. It starts at the
        // first call whose row is wholly in view (its stack above drawn as it is, clipped), and the first move
        // that would leave the window ends at its edge: the excerpt fades and starts over. A box wholly in view
        // replays as before (back to its first frame, a pause). Per box its own cycle; the visits are built when
        // the boxes change, the excerpt (with each move's stacks and ends) when the window or the visits change,
        // not per frame.
        readonly System.Diagnostics.Stopwatch _replayClock = System.Diagnostics.Stopwatch.StartNew();
        readonly Dictionary<string, ReplayState> _replayStates = new Dictionary<string, ReplayState>();
        int _replayVersion;         // a layout or a collapse: the rows moved or changed, the visits anew
        Rect? _viewport;            // the part of the page in the window (its ScrollViewer's), null: all of it
        ScrollViewer? _scroller;
        bool _replayDrewNothing;

        sealed class ReplayState
        {
            public Box? Box;                                  // the box its visits are of
            public int Version = -1;
            public List<(int Row, int Loop, string Id)> Visits = new List<(int, int, string)>(); // Id: the row's node, which visit of it
            public Rect Viewport = Rect.Empty;                // the window the excerpt is for
            public double ScrollY;                            // ... and how far its box's rows were scrolled
            public double ScrollX;                            // ... and sideways
            public int Restarts;                              // excerpts started over (not gone on from the move playing)
            public readonly List<ReplayStep> Steps = new List<ReplayStep>();
            public double Cycle, Start;                       // seconds; Start on the replay's clock
            public bool Natural;                              // the whole replay in view
            public int First, Last;                           // the excerpt's visits
            public Geometry? Clip;                            // the window over the box's rows
            public Dictionary<int, double[]> Toggles = new Dictionary<int, double[]>(); // per line column (x rounded): the [+]/[−] middles (y) on it
            public List<(Point At, bool Ring)> Stops = new List<(Point, bool)>(); // the static stops on the lines (in the window)
            // A move playing when the excerpt was rebuilt (a scroll), its ends kept until it (and its fade) is over:
            // the start clamped to the new window would make its end jump.
            public ReplayStep? Held;
            public double HeldStart, HeldEnd, HeldUntil;
        }

        enum ReplayKind { Call, Back, Show, Fade, Pause }

        sealed class ReplayStep
        {
            public ReplayKind Kind;
            public string Key = "";       // the move (its kind, from and to visits, edge or not): where a rebuilt excerpt goes on
            public int From, To;          // rows
            public int Loop = -1;         // a loop's next round: its arrow lit
            public double Move, Hold, At; // seconds; At: its start in the cycle
            public double? Edge;          // the move ends at the window's edge (this y)
            public ReplayStep? Of;        // a fade: the move it fades
            // The move, worked out with the excerpt: the stacks before and after, what both share, the call the line
            // slides from (-1: none), a call on the old stack made again (a loop's next round), and the new call's
            // end moving from StartY to EndY (the edge, or its row).
            public int[] Old = Array.Empty<int>(), New = Array.Empty<int>();
            public int Common, Sibling = -1;
            public bool Again;
            public double StartY, EndY;
        }

        void HookScroller()
        {
            var scroller = Parent as ScrollViewer;
            if (scroller != _scroller)
            {
                if (_scroller != null)
                    _scroller.ScrollChanged -= OnScrollerChanged;
                _scroller = scroller;
                if (scroller != null)
                    scroller.ScrollChanged += OnScrollerChanged;
            }
            UpdateViewport();
        }

        void UnhookScroller()
        {
            if (_scroller != null)
                _scroller.ScrollChanged -= OnScrollerChanged;
            _scroller = null;
            _replayTimer.Stop();
            _replayStates.Clear();
        }

        void OnScrollerChanged(object sender, ScrollChangedEventArgs e)
        {
            UpdateViewport();
            // The window got higher or lower: the boxes' height limits anew, once the resizing rests (a layout of a large
            // page takes a while).
            // Wider or narrower, the boxes fitted to its width: these anew too.
            if (_boxes.Count > 0 && (e.ViewportHeightChange != 0 && Math.Abs((_scroller?.ViewportHeight ?? 0) - _boxLimitFor) > 40 ||
                e.ViewportWidthChange != 0 && FitWidth && Math.Abs(FitRoom() - _fittedFor) > 1))
            {
                _relimit ??= new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background,
                    Dispatcher) { Interval = TimeSpan.FromMilliseconds(200) };
                _relimit.Stop();
                _relimit.Tick -= OnRelimit;
                _relimit.Tick += OnRelimit;
                _relimit.Start();
            }
        }

        System.Windows.Threading.DispatcherTimer? _relimit;

        void OnRelimit(object? sender, EventArgs e)
        {
            _relimit?.Stop();
            Layout(sizesOnly: true); // only the boxes' heights limited anew
            InvalidateMeasure();
            InvalidateVisual();
            Replay();
        }

        // Rows are drawn only near the window: Godot's main box with all its calls opened (Expand all, more than
        // 100,000 rows) took seconds to draw, and with the numbers redrawn every second or two the window did not answer, a
        // scroll came 10 s late. The part drawn (NaN: all); scrolled out of it, the page is drawn again.
        double _drawnTop = double.NaN, _drawnBottom = double.NaN;

        /// <summary>All rows drawn, not only those near the window (a picture of the whole page).</summary>
        public bool DrawAll { get; set; }

        void UpdateViewport()
        {
            _viewport = _scroller != null && _scroller.ViewportWidth > 0 && _scroller.ViewportHeight > 0
                ? new Rect(_scroller.HorizontalOffset, _scroller.VerticalOffset, _scroller.ViewportWidth, _scroller.ViewportHeight)
                : (Rect?)null;
            if (_viewport is Rect seen && !double.IsNaN(_drawnTop) && (seen.Top < _drawnTop || seen.Bottom > _drawnBottom))
                InvalidateVisual(); // scrolled past the rows drawn
            if (_replayTimer.IsEnabled)
                DrawReplay(); // at once: a stopped excerpt starts again, a moved one goes on
        }

        Rect ReplayView() => _viewport ?? new Rect(0, 0, Math.Max(ActualWidth, 1), Math.Max(ActualHeight, 1));

        List<Box> AnimatedBoxes() => _boxes.Where(b => b.Kids.Count > 0 && !b.Hidden && (_animateAll || b.Key == _hover)).ToList();

        // Which boxes replay changed (the mouse, Animate all boxes) or the boxes did: the timer on or off. A box's
        // visits are kept unless the box or the layout changed (a hover over another box rebuilt them all).
        void Replay()
        {
            var boxes = AnimatedBoxes();
            var keys = new HashSet<string>(boxes.Select(b => b.Key));
            foreach (var key in _replayStates.Keys.Where(k => !keys.Contains(k)).ToList())
                _replayStates.Remove(key);
            if (boxes.Count == 0)
            {
                _replayTimer.Stop();
                using (_replay.RenderOpen()) { }
                return;
            }
            if (!_replayTimer.IsEnabled)
                _replayTimer.Start();
            _replayDrewNothing = false;
            DrawReplay();
        }

        void DrawReplay()
        {
            var boxes = AnimatedBoxes();
            if (boxes.Count == 0)
            {
                Replay();
                return;
            }
            double now = _replayClock.Elapsed.TotalSeconds;
            var view = ReplayView();
            var playing = new List<(Box Box, ReplayState State)>();
            foreach (var b in boxes)
                if (ReplayStateOf(b, view, now) is ReplayState state)
                    playing.Add((b, state));
            if (playing.Count == 0 && _replayDrewNothing)
                return; // nothing in view: the layer stays empty, not redrawn every 30 ms
            _replayDrewNothing = playing.Count == 0;
            using (var dc = _replay.RenderOpen())
                foreach (var (b, state) in playing)
                    DrawReplay(dc, b, state, now);
        }

        ReplayState? ReplayStateOf(Box b, Rect view, double now)
        {
            if (!_replayStates.TryGetValue(b.Key, out var state))
                _replayStates[b.Key] = state = new ReplayState();
            return Advance(state, b, view, now);
        }

        // A box's replay state brought to the window and the boxes now (null: nothing to play in view).
        ReplayState? Advance(ReplayState state, Box b, Rect view, double now)
        {
            if (!b.Area.IntersectsWith(view))
            {
                // Out of the window: nothing worked out for it (also not its visits); back in view, it starts over.
                state.Steps.Clear();
                state.Cycle = 0;
                state.Viewport = Rect.Empty;
                return null;
            }
            bool relaid = state.Box != b || state.Version != _replayVersion;
            if (relaid)
            {
                state.Box = b;
                state.Version = _replayVersion;
                state.Visits = ReplayVisits(b);
                state.Viewport = Rect.Empty;
            }
            // A scrolling box: its rows shown are the window (scrolled-out calls are not in view).
            if (b.Scrolls)
                view = Rect.Intersect(view, RowsArea(b));
            if (b.ScrollsX)
                view = Rect.Intersect(view, TreeArea(b)); // its call lines scrolled under the loop arrows: not shown
            if (view.IsEmpty)
            {
                state.Steps.Clear();
                state.Viewport = Rect.Empty;
                return null;
            }
            if (state.Viewport != view || state.ScrollY != b.ScrollY || state.ScrollX != b.ScrollX)
            {
                state.Viewport = view;
                state.ScrollY = b.ScrollY;
                state.ScrollX = b.ScrollX;
                Excerpt(b, state, view, now, relaid);
            }
            return state.Steps.Count > 0 ? state : null;
        }

        // One call of the box's first frame, replayed: its calls in order, depth first; the calls of a loop (its
        // arrow's rows) as often as it repeats (×2: twice, more: three times), a loop inside a repeated one once
        // (each loop's rounds inside the other's: MariaDB, all opened, ran out of memory), so a row is
        // visited at most three times. Only what ran lately: a row called in the last RecentSeconds, or with such
        // a call below it.
        const int MaxReplayVisits = 20_000;

        List<(int Row, int Loop, string Id)> ReplayVisits(Box b)
        {
            var visits = new List<(int Row, int Loop)>();
            if (b.LineRoot < 0)
                return new List<(int, int, string)>();
            var recent = new Dictionary<int, bool>();
            bool Recent(int r)
            {
                if (recent.TryGetValue(r, out bool known))
                    return known;
                var (index, leaf) = b.Rows[r];
                double ago = Current(b, leaf?.Node ?? b.Frames[index]).LastAgoMs;
                bool now = !double.IsNaN(ago) && ago < RecentSeconds * 1000 || (leaf?.Threads ?? b.EndingAt[index]).Count > 0;
                recent[r] = now; // before the calls below it: no cycle through a row being asked
                return recent[r] = now || b.Kids.TryGetValue(r, out var kids) && kids.Any(Recent);
            }
            int Rounds(string label) => int.TryParse(new string(label.SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray()), out int n) ? Math.Max(2, Math.Min(3, n)) : 2;
            void Walk(int r, int loop, bool inRounds)
            {
                if (visits.Count >= MaxReplayVisits)
                    return;
                visits.Add((r, loop));
                if (!b.Kids.TryGetValue(r, out var kids))
                    return;
                for (int i = 0; i < kids.Count;)
                {
                    int k = kids[i];
                    int at = b.Loops.FindIndex(l => k >= l.First && k <= l.Last);
                    if (at < 0)
                    {
                        if (Recent(k))
                            Walk(k, loop, inRounds);
                        i++;
                        continue;
                    }
                    var body = new List<int>();
                    while (i < kids.Count && kids[i] >= b.Loops[at].First && kids[i] <= b.Loops[at].Last)
                        body.Add(kids[i++]);
                    body.RemoveAll(x => !Recent(x));
                    int rounds = inRounds ? 1 : Rounds(b.Loops[at].Label);
                    for (int round = 0; round < rounds; round++)
                        foreach (int x in body)
                            Walk(x, round > 0 ? at : loop, inRounds || rounds > 1);
                }
            }
            Walk(b.LineRoot, -1, false);
            var seen = new Dictionary<int, int>();
            return visits.Select(v =>
            {
                seen[v.Row] = seen.TryGetValue(v.Row, out int n) ? n + 1 : 1;
                var (index, leaf) = b.Rows[v.Row];
                return (v.Row, v.Loop, (leaf?.Node ?? b.Frames[index]).Key + "#" + seen[v.Row]);
            }).ToList();
        }

        bool RowInView(Box b, int row, Rect view)
        {
            double top = RowTop(b, row);
            return top >= view.Top - 0.5 && top + RowHeight <= view.Bottom + 0.5;
        }

        // The part of the replay in the window: its steps, and where in it the box is. A rebuilt excerpt goes on in
        // the same move (or its fade) at the same point when that move is in it unchanged (same visits, an edge move
        // still one), else it starts over. A scroll (the rows where they were): the move keeps its ends, so its end
        // does not jump; a new layout (an update, a collapse: the rows moved): its ends are the new ones.
        void Excerpt(Box b, ReplayState state, Rect view, double now, bool relaid)
        {
            string? keepKey = null;
            double keepInto = 0, keepF = 0, keepStart = 0, keepEnd = 0;
            ReplayStep? keepMove = null; // the move playing, or the one fading
            if (Playing(state, now) is { } playing)
            {
                (keepKey, keepInto) = (playing.Step.Key, playing.Into);
                keepMove = playing.Step.Kind == ReplayKind.Call ? playing.Step : playing.Step.Kind == ReplayKind.Fade ? playing.Step.Of : null;
                if (keepMove != null)
                {
                    keepF = playing.Step.Kind == ReplayKind.Fade ? 1 : keepMove.Move > 0 ? Clamp01(playing.Into / keepMove.Move) : 1;
                    (keepStart, keepEnd) = Ends(state, keepMove, now);
                }
            }
            state.Steps.Clear();
            state.Natural = false;
            state.Clip = null;
            var v = state.Visits;
            var columns = b.Column.Where(c => c >= 0).Select(c => LineX(b, c)).ToList();
            double rowsTop = FramesTop(b);
            var rows = new Rect(b.Area.X, rowsTop, b.Area.Width, Math.Max(0, b.Area.Bottom - rowsTop));
            var clip = Rect.Intersect(view, rows);
            bool inView = v.Count >= 2 && columns.Count > 0 && columns.Max() + 4 >= view.Left && columns.Min() - 4 <= view.Right && !clip.IsEmpty;
            int first = inView ? v.FindIndex(x => RowInView(b, x.Row, view)) : -1;
            if (first >= 0)
            {
                bool cut = first > 0;
                if (cut)
                {
                    var show = Transition(b, v[first].Row, v[first].Row, false);
                    state.Steps.Add(new ReplayStep { Kind = ReplayKind.Show, Key = "S|" + v[first].Id, From = v[first].Row, To = v[first].Row, New = show.New, Move = 0.3 });
                }
                int last = first;
                for (int i = first + 1; i < v.Count; i++)
                {
                    int from = v[i - 1].Row, to = v[i].Row, caller = b.CallerOf[to];
                    if (caller < 0)
                        break;
                    var (old, neu, common, sibling, again) = Transition(b, from, to, false);
                    bool lit = Lit(b, to);
                    double origin = sibling >= 0 ? RowY(b, sibling) : PieceStart(b, caller, to), target = RowY(b, to);
                    // The end moves only in the window: from outside (a slide from a call above it, a call made again
                    // pulled back to its caller out of view) it comes in at the edge.
                    double start = Math.Max(view.Top, Math.Min(view.Bottom, origin));
                    bool retracts = old.Length > (sibling >= 0 ? common + 1 : common);
                    // A call made alone lights its caller's [−]: quick, a run of them lighting one after another.
                    double move = again ? (lit ? 0.3 : 0.5) : lit ? 0.12 : 0.35 + (retracts && sibling >= 0 ? 0.12 : 0);
                    var step = new ReplayStep
                    {
                        Kind = ReplayKind.Call, Key = "C|" + v[i - 1].Id + ">" + v[i].Id, From = from, To = to, Loop = v[i].Loop,
                        Old = old, New = neu, Common = common, Sibling = sibling, Again = again, StartY = start, EndY = target,
                        Move = Math.Max(0.1, move), // coming in at the edge: as a move of its own (a share of the whole was a dash)
                        Hold = !b.Kids.ContainsKey(to) ? 0.3 : lit ? 0 : 0.05,
                    };
                    if (!RowInView(b, to, view))
                    {
                        cut = true;
                        // A line going out of the window: up to the edge it crosses between its start and its row (a lit
                        // [−] or a call made again has no move out; a row cut by the edge with its middle in view: none,
                        // the excerpt ends before it). Its time: the part in view.
                        double edge = target < view.Top ? view.Top : view.Bottom;
                        if (!lit && !again && (edge - start) * (target - edge) > 0 && Math.Abs(edge - start) >= 2)
                        {
                            step.Key += "|edge";
                            step.Edge = step.EndY = edge;
                            step.Hold = 0;
                            step.Move = Math.Max(0.1, move * Math.Abs(edge - start) / Math.Max(1, Math.Abs(target - origin)));
                            state.Steps.Add(step);
                            last = i;
                        }
                        break;
                    }
                    state.Steps.Add(step);
                    last = i;
                }
                if (!state.Steps.Any(s => s.Kind == ReplayKind.Call))
                    state.Steps.Clear(); // no move in view
                else if (!cut)
                {
                    state.Natural = true;
                    var back = Transition(b, v[v.Count - 1].Row, b.LineRoot, true);
                    state.Steps.Add(new ReplayStep { Kind = ReplayKind.Back, Key = "B|" + v[v.Count - 1].Id, From = v[v.Count - 1].Row, To = b.LineRoot, Old = back.Old, New = back.New, Common = back.Common, Move = 0.45 });
                    state.Steps.Add(new ReplayStep { Kind = ReplayKind.Pause, Key = "P|" + v[v.Count - 1].Id, From = b.LineRoot, To = b.LineRoot, Hold = 1 });
                }
                else
                {
                    var end = state.Steps[state.Steps.Count - 1];
                    state.Steps.Add(new ReplayStep { Kind = ReplayKind.Fade, Key = "F|" + end.Key, From = end.From, To = end.To, Of = end, Move = 0.3 });
                }
                state.First = first;
                state.Last = last;
                if (state.Steps.Count > 0)
                {
                    state.Toggles = TogglesOnLines(b);
                    state.Stops = StopsOnLines(b, clip);
                    var geometry = new RectangleGeometry(clip);
                    geometry.Freeze();
                    state.Clip = geometry;
                }
            }
            double at = 0;
            foreach (var step in state.Steps)
            {
                step.At = at;
                at += step.Move + step.Hold;
            }
            state.Cycle = at;
            var same = keepKey == null ? null : state.Steps.FirstOrDefault(s => s.Key == keepKey);
            state.Held = null;
            double into = keepInto;
            var sameMove = same == null ? null : same.Kind == ReplayKind.Call ? same : same.Kind == ReplayKind.Fade ? same.Of : null;
            if (same != null && keepMove != null && sameMove != null)
            {
                if (relaid)
                {
                    // The rows moved: the same move goes on at the same point of it, on its new ends.
                    if (same.Kind == ReplayKind.Call)
                        into = keepInto <= keepMove.Move ? keepF * same.Move : same.Move + Math.Min(keepInto - keepMove.Move, same.Hold);
                }
                else
                {
                    // A scroll: it goes on from where its end is now, with its old ends, when the rest of its way is in
                    // the window (else it starts over).
                    bool In(double y) => y >= view.Top - 0.5 && y <= view.Bottom + 0.5;
                    double endNow = EndAt(keepMove, keepF, keepStart, keepEnd, out _);
                    if (!In(endNow) || !In(keepEnd) || keepMove.Again && keepF < PullTime && !In(keepStart))
                        same = null;
                    else
                    {
                        if (same.Kind == ReplayKind.Call)
                            into = keepInto <= keepMove.Move ? keepF * same.Move : same.Move + Math.Min(keepInto - keepMove.Move, same.Hold);
                        if (keepStart != sameMove.StartY || keepEnd != sameMove.EndY)
                            (state.Held, state.HeldStart, state.HeldEnd) = (sameMove, keepStart, keepEnd);
                    }
                }
            }
            state.Start = same != null ? now - (same.At + Math.Min(into, same.Move + same.Hold)) : now;
            if (same == null)
                state.Restarts++; // for the scroll test: a move of the same key after a restart is not one that went on
            if (state.Held is ReplayStep held)
            {
                int next = state.Steps.IndexOf(held) + 1;
                bool fades = next < state.Steps.Count && state.Steps[next].Kind == ReplayKind.Fade;
                state.HeldUntil = state.Start + held.At + held.Move + held.Hold + (fades ? state.Steps[next].Move : 0);
            }
        }

        // A move's ends now: the ones kept across a rebuild while it plays, else its own.
        static (double Start, double End) Ends(ReplayState state, ReplayStep step, double now) =>
            state.Held == step && now < state.HeldUntil ? (state.HeldStart, state.HeldEnd) : (step.StartY, step.EndY);

        const double PullTime = 0.4; // of a move: what the previous call called is pulled back in this part of it

        // Where the new call's end is at f (0..1 of the move), and how far its piece has grown.
        static double EndAt(ReplayStep step, double f, double start, double end, out double grow)
        {
            if (step.Again) // pulled back to its caller, then growing again
            {
                if (f < PullTime)
                {
                    double r = EaseOut(Clamp01(f / PullTime));
                    grow = 1 - r;
                    return end + (start - end) * r;
                }
                grow = EaseOut(Clamp01((f - PullTime) / (1 - PullTime)));
                return start + (end - start) * grow;
            }
            bool retracts = step.Old.Length > (step.Sibling >= 0 ? step.Common + 1 : step.Common);
            double fs = retracts && step.Sibling >= 0 ? Clamp01((f - 0.25) / 0.75) : f;
            grow = step.Edge != null ? fs : step.Sibling >= 0 ? Smooth(fs) : EaseOut(fs);
            return start + (end - start) * grow;
        }

        static (ReplayStep Step, double Into)? Playing(ReplayState state, double now)
        {
            if (state.Cycle <= 0 || state.Steps.Count == 0)
                return null;
            double t = (now - state.Start) % state.Cycle;
            if (t < 0)
                t += state.Cycle;
            int lo = 0, hi = state.Steps.Count - 1; // the last step starting at or before t
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (state.Steps[mid].At <= t)
                    lo = mid;
                else
                    hi = mid - 1;
            }
            return (state.Steps[lo], t - state.Steps[lo].At);
        }

        // From the stack at one row to the stack at the next: both stacks, the part they share, the call the line
        // slides from (the previous call of the same caller; -1: the new call grows from its caller), and whether
        // the new call is on the old stack (a loop's next round: the call ends and is made again). Back: to the
        // first frame (nothing made again).
        (int[] Old, int[] New, int Common, int Sibling, bool Again) Transition(Box b, int from, int to, bool back)
        {
            int[] StackOf(int r)
            {
                var list = new List<int>();
                for (int x = r; x >= 0; x = x == b.LineRoot ? -1 : b.CallerOf[x])
                    list.Add(x);
                list.Reverse();
                return list.ToArray();
            }
            var old = StackOf(from);
            var neu = StackOf(to);
            int common = 0;
            while (common < old.Length && common < neu.Length && old[common] == neu[common])
                common++;
            bool again = !back && common == neu.Length && neu.Length > 1;
            if (again)
                common = neu.Length - 1; // its own piece is not shared: it ends and is made again
            int sibling = !again && !back && common < old.Length && common == neu.Length - 1 && b.CallerOf[old[common]] == b.CallerOf[to] ? old[common] : -1;
            return (old, neu, common, sibling, again);
        }

        // A call its caller makes alone: the caller's [+]/[−] lit, no line.
        bool Lit(Box b, int row)
        {
            int caller = row >= 0 && row < b.CallerOf.Length ? b.CallerOf[row] : -1;
            return caller >= 0 && b.Kids.TryGetValue(caller, out var kids) && kids.Count == 1 && caller < b.Toggle.Length && b.Toggle[caller] != 0;
        }

        // Where a call's line starts: at its caller's row, clear of its [+]/[−] (half the square, a gap, the line's
        // round cap), not behind it.
        const double ToggleClear = 7;

        double PieceStart(Box b, int caller, int row)
        {
            double y = RowY(b, caller);
            return HasToggleOnLine(b, caller) ? y + Math.Sign(RowY(b, row) - y) * ToggleClear : y;
        }

        bool HasToggleOnLine(Box b, int row) => _linesAtToggles && row >= 0 && row < b.Toggle.Length && b.Toggle[row] != 0;

        static readonly string[] RunKeys = Enumerable.Range(0, 11).Select(i => "ParallelStacksView.Run" + i).ToArray();
        static readonly Func<Tuple<Brush, Pen, Pen, Pen>>[] RunMakers = Enumerable.Range(0, 11).Select(i => (Func<Tuple<Brush, Pen, Pen, Pen>>)(() => MakeRun(i))).ToArray();

        // The replay's colour, a stronger purple than the call lines', at 11 steps of opacity (frozen, cached per
        // theme): dot, line, highlighted chevron and normal chevron.
        static Tuple<Brush, Pen, Pen, Pen> MakeRun(int i)
        {
            var c = Theme.C(0x53, 0x4A, 0xB7);
            var fill = Freeze(new SolidColorBrush(Color.FromArgb((byte)(255 * i / 10), c.R, c.G, c.B)));
            var line = Freeze(new Pen(fill, 3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
            return Tuple.Create<Brush, Pen, Pen, Pen>(fill, line, Freeze(ChevronPen(fill, 2.6)), Freeze(ChevronPen(fill, 2)));
        }

        static Tuple<Brush, Pen, Pen, Pen> Run(double alpha)
        {
            int i = (int)Math.Round(Math.Max(0, Math.Min(1, alpha)) * 10);
            return Theme.Cached(RunKeys[i], RunMakers[i]);
        }

        // A call's piece of the replay: its caller's [+]/[−] lit (a call made alone), else the line up its caller's
        // column from its caller to `to`. No piece across to the row.
        void Piece(DrawingContext dc, Box b, int row, double to, double grow, double alpha)
        {
            int caller = b.CallerOf[row];
            if (caller < 0 || alpha <= 0.05)
                return;
            if (Lit(b, row))
            {
                if (grow > 0.05)
                    DrawRowChevron(dc, ToggleArea(b, caller), b.Toggle[caller] != 1, Run(alpha * grow).Item3);
                return;
            }
            double from = PieceStart(b, caller, row), x = LineX(b, b.Column[caller]);
            if ((to - from) * (RowY(b, row) - from) <= 0)
                return; // not grown yet (or pulled back wholly)
            // Around every [+]/[−] on its column (a library caller's code call can have one there): not over it.
            var pen = Run(alpha).Item2;
            double lo = Math.Min(from, to), hi = Math.Max(from, to);
            if (_replayToggles != null && _replayToggles.TryGetValue((int)Math.Round(x), out var ys))
                for (int i = FirstAtOrAbove(ys, lo - ToggleClear); i < ys.Length && ys[i] - ToggleClear < hi; i++)
                {
                    double y = ys[i];
                    if (y + ToggleClear <= lo)
                        continue;
                    if (y - ToggleClear > lo)
                        dc.DrawLine(pen, new Point(x, lo), new Point(x, y - ToggleClear));
                    lo = y + ToggleClear;
                }
            if (hi > lo)
                dc.DrawLine(pen, new Point(x, lo), new Point(x, hi));
        }

        Dictionary<int, double[]>? _replayToggles; // the box being drawn: its [+]/[−] middles per line column

        // The first index of a sorted array whose value is at least v (its length: none).
        static int FirstAtOrAbove(double[] ys, double v)
        {
            int lo = 0, hi = ys.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (ys[mid] < v)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        // Per line column (x rounded) the middles of the [+]/[−] squares on it.
        Dictionary<int, double[]> TogglesOnLines(Box b)
        {
            var at = new Dictionary<int, List<double>>();
            for (int r = 0; r < b.Rows.Count && r < b.Toggle.Length; r++)
                if (b.Toggle[r] != 0)
                {
                    double nest = r < b.Nest.Length ? b.Nest[r] * OpenIndent : 0;
                    int x = (int)Math.Round(b.Area.X + b.Indent - b.ScrollX + b.Gutter + TextPad + 12 + nest + 4.5);
                    if (!at.TryGetValue(x, out var list))
                        at[x] = list = new List<double>();
                    list.Add(RowY(b, r));
                }
            return at.ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(y => y).ToArray());
        }

        // Recolor the row's existing mark, including the chevron when it replaces a dot.
        readonly List<(int Row, double Alpha)> _marks = new List<(int, double)>(); // the box being drawn: its marks, drawn last

        void Mark(DrawingContext dc, Box b, int row, double alpha)
        {
            if (row >= 0 && alpha > 0.05)
                _marks.Add((row, alpha));
        }

        void DrawMark(DrawingContext dc, Box b, int row, double alpha)
        {
            if (row < 0 || row >= b.RingColumn.Length || alpha <= 0.05)
                return;
            if (_linesAtToggles && row < b.Toggle.Length && b.Toggle[row] != 0 && b.RingColumn[row] == b.Column[row])
            {
                DrawRowChevron(dc, ToggleArea(b, row), b.Toggle[row] != 1, Run(alpha).Item4);
                return;
            }
            if (b.RingColumn[row] >= 0)
                dc.DrawEllipse(Run(alpha).Item1, null, new Point(LineX(b, b.RingColumn[row]), RowY(b, row)), 3.6, 3.6);
        }

        // The stops DrawCallLines draws (a call's ring or dot on its caller's line), in the window: drawn again over
        // the replay's line, so a line passing a call's ring does not look like arriving there.
        List<(Point At, bool Ring)> StopsOnLines(Box b, Rect clip)
        {
            var stops = new List<(Point, bool)>();
            if (b.Kids.Count == 0)
                return stops;
            var recent = RecentRows(b);
            var called = new HashSet<int>(b.Kids.Values.SelectMany(k => k));
            for (int r = 0; r < b.Rows.Count; r++)
            {
                if (RowY(b, r) is double y && (y < clip.Top - 4 || y > clip.Bottom + 4)) // in the window first: recent is asked per row
                    continue;
                if (b.Column[r] < 0 || r != b.LineRoot && !called.Contains(r) && !b.Kids.ContainsKey(r) || !recent(r))
                    continue;
                if (_linesAtToggles && r < b.Toggle.Length && b.Toggle[r] != 0 && b.RingColumn[r] == b.Column[r])
                    continue; // its [+] is the mark
                var at = new Point(LineX(b, b.RingColumn[r]), y);
                stops.Add((at, b.CallerOf[r] >= 0 && b.Kids.TryGetValue(b.CallerOf[r], out var siblings) && siblings.Count >= 2));
            }
            return stops;
        }

        Rect ToggleArea(Box b, int row)
        {
            double nest = row < b.Nest.Length ? b.Nest[row] * OpenIndent : 0;
            return new Rect(b.Area.X + b.Indent - b.ScrollX + b.Gutter + TextPad + 12 + nest, RowTop(b, row) + (RowHeight - 9) / 2, 9, 9);
        }

        static Pen ChevronPen(Brush ink, double width) =>
            new Pen(ink, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

        // Static and animated rows use the same strokes. The cached pens avoid creating
        // new geometries for every step of the stack animation.
        static void DrawRowChevron(DrawingContext dc, Rect area, bool open, Pen pen)
        {
            double x = area.X + area.Width / 2, y = area.Y + area.Height / 2;
            var middle = open ? new Point(x, y + 2) : new Point(x + 2, y);
            dc.DrawLine(pen, open ? new Point(x - 4, y - 2) : new Point(x - 2, y - 4), middle);
            dc.DrawLine(pen, middle, open ? new Point(x + 4, y - 2) : new Point(x - 2, y + 4));
        }

        static double EaseOut(double t) => 1 - Math.Pow(1 - t, 3);
        static double Smooth(double t) => t * t * (3 - 2 * t);
        static double Clamp01(double t) => Math.Max(0, Math.Min(1, t));

        void DrawReplay(DrawingContext dc, Box b, ReplayState state, double now)
        {
            if (state.Clip == null || Playing(state, now) is not { } playing)
                return;
            var (step, into) = playing;
            _replayToggles = state.Toggles;
            _marks.Clear();
            dc.PushClip(state.Clip);
            double f = step.Move > 0 ? Clamp01(into / step.Move) : 1;
            switch (step.Kind)
            {
                case ReplayKind.Show: // the excerpt's first call: its stack fading in
                    for (int i = 1; i < step.New.Length; i++)
                    {
                        Piece(dc, b, step.New[i], RowY(b, step.New[i]), 1, f);
                        Mark(dc, b, step.New[i], f);
                    }
                    break;
                case ReplayKind.Fade:
                    if (step.Of != null)
                    {
                        var (fromY, toY) = Ends(state, step.Of, now);
                        DrawMove(dc, b, step.Of, 1, 1 - f, fromY, toY);
                    }
                    break;
                case ReplayKind.Pause:
                    break;
                default:
                    var (startY, endY) = Ends(state, step, now);
                    DrawMove(dc, b, step, f, 1, startY, endY);
                    break;
            }
            // The stops on the lines over the replay's line (as drawn on the page), then the marks of the calls on the stack.
            foreach (var (at, ring) in state.Stops)
                if (ring)
                    dc.DrawEllipse(BoxFill, CallDotPen, at, 3, 3);
                else
                    dc.DrawEllipse(CallBrush, null, at, 2, 2);
            foreach (var (row, alpha) in _marks)
                DrawMark(dc, b, row, alpha);
            dc.Pop();
        }

        // A move: what both stacks share as it is; what the previous call called pulled back to where it hangs,
        // fading; the new call's line growing (sliding from the previous call of its caller), or its caller's [+]/[−]
        // lighting up; each call on the stack its own mark lit, the new one's when its line arrives. A call made
        // again (a loop's next round): it is pulled back too, then grows again.
        void DrawMove(DrawingContext dc, Box b, ReplayStep step, double f, double alpha, double startY, double endY)
        {
            bool back = step.Kind == ReplayKind.Back;
            var (old, neu, common, sibling) = (step.Old, step.New, step.Common, step.Sibling);
            if (!back && step.Edge == null && alpha >= 1 && step.Loop >= 0 && step.Loop < b.LoopAt.Count) // a loop's next round: its arrow lit
            {
                var (lx, lright, ltop, lbottom) = b.LoopAt[step.Loop];
                dc.DrawLine(LoopRunPen, new Point(lright, ltop), new Point(lx, ltop));
                dc.DrawLine(LoopRunPen, new Point(lx, ltop), new Point(lx, lbottom));
                dc.DrawLine(LoopRunPen, new Point(lx, lbottom), new Point(lright - 1, lbottom));
            }
            for (int i = 1; i < common; i++)
            {
                Piece(dc, b, neu[i], RowY(b, neu[i]), 1, alpha);
                Mark(dc, b, neu[i], alpha);
            }
            // Pulled back: what the old stack has below the shared part (and below the call slid from; a call made
            // again: its own piece separately, below).
            int pulled = sibling >= 0 || step.Again ? common + 1 : common;
            double r = EaseOut(Clamp01(back ? f : f / PullTime));
            for (int i = Math.Max(1, pulled); i < old.Length; i++)
            {
                int o = old[i], caller = b.CallerOf[o];
                double y = RowY(b, o), start = PieceStart(b, caller, o);
                Piece(dc, b, o, y + (start - y) * r, 1 - r, alpha * (1 - 0.7 * r));
                Mark(dc, b, o, alpha * (1 - r));
            }
            if (back)
                return;
            int to = neu[neu.Length - 1];
            // A call made again: its piece pulled back with the rest, then growing again.
            double at = EndAt(step, f, startY, endY, out double grow);
            Piece(dc, b, to, at, grow, alpha);
            if (sibling >= 0)
                Mark(dc, b, sibling, alpha * (1 - grow)); // the call slid from: no longer on the stack
            if (step.Edge == null)
                Mark(dc, b, to, alpha * Clamp01((grow - 0.7) / 0.3)); // arrived (a move out at the edge does not)
        }

        /// <summary>For tests: per box replayed, the part of the replay in the window and its moves (with --stacks-animate).</summary>
        public string DescribeReplay()
        {
            var window = ReplayView();
            double now = _replayClock.Elapsed.TotalSeconds;
            var text = new System.Text.StringBuilder($"window y {window.Top:0}-{window.Bottom:0}, x {window.Left:0}-{window.Right:0}\n");
            foreach (var b in AnimatedBoxes())
            {
                string name = b.Frames.Count > 0 ? ViewText.Short(b.Frames[0].Function) : b.Key;
                var state = ReplayStateOf(b, window, now);
                // A scrolling box: its window is its rows shown, as the replay's (Advance).
                var view = b.Scrolls ? Rect.Intersect(window, RowsArea(b)) : window;
                if (b.ScrollsX && !view.IsEmpty)
                    view = Rect.Intersect(view, TreeArea(b));
                if (state == null)
                {
                    text.Append($"replay {name}: none in the window\n");
                    continue;
                }
                string Row(int r)
                {
                    var (index, leaf) = b.Rows[r];
                    return ViewText.Short((leaf?.Node ?? b.Frames[index]).Function) + $" (row {r})";
                }
                var calls = state.Steps.Where(s => s.Kind == ReplayKind.Call).ToList();
                var edge = calls.LastOrDefault(s => s.Edge != null);
                int outside = calls.Count(s => s.Edge == null && !RowInView(b, s.To, view));
                // An edge move must start in the window and go toward the edge its row is beyond.
                // An edge move: to the edge its row is beyond, the edge between its start and its row; any move: its
                // ends in the window.
                int wrong = calls.Count(s => s.Edge is double y && ((RowY(b, s.To) < view.Top ? y != view.Top : y != view.Bottom)
                    || (y - s.StartY) * (RowY(b, s.To) - y) <= 0));
                int endsOutside = calls.Count(s => s.StartY < view.Top - 0.5 || s.StartY > view.Bottom + 0.5 || s.EndY < view.Top - 0.5 || s.EndY > view.Bottom + 0.5);
                int lit = calls.Count(s => Lit(b, s.To));
                text.Append($"replay {name}: visits {state.First + 1}-{state.Last + 1} of {state.Visits.Count}, from {Row(state.Visits[state.First].Row)}, " +
                    (edge != null ? $"ends at the window's edge y {edge.Edge:0} toward {Row(edge.To)}" : state.Natural ? "whole replay, back to the first frame" : "ends at its last call in the window") +
                    $", {calls.Count} moves ({lit} lit [−], {calls.Count(s => s.Again)} made again), arrivals outside the window {outside}, wrong edge moves {wrong}, move ends outside the window {endsOutside}, cycle {state.Cycle:0.0} s\n");
                foreach (var s in calls)
                    text.Append($"  move {Row(s.From)} > {Row(s.To)}: y {s.StartY:0} > {s.EndY:0}, {s.Move:0.00} s" +
                        (s.Edge != null ? ", edge" : "") + (s.Again ? ", again" : "") + (s.Sibling >= 0 ? ", slides" : "") + (Lit(b, s.To) ? ", lit [−]" : "") + "\n");
            }
            // Every move of each excerpt at 30 % and 70 % of it, and its fade at half, with the window moved 8 px and
            // then 8 px more, down and up, at that moment (scrolls): a move that goes on keeps its end where it is
            // (the start clamped to the new window made it jump), else it starts over. On states of its
            // own: the replay playing is not touched.
            int kept = 0, restarted = 0;
            double jump = 0;
            double EndNow(ReplayState st, (ReplayStep Step, double Into) p)
            {
                var move = p.Step.Kind == ReplayKind.Fade ? p.Step.Of! : p.Step;
                var (startY, endY) = Ends(st, move, now);
                double part = p.Step.Kind == ReplayKind.Fade ? 1 : move.Move > 0 ? Clamp01(p.Into / move.Move) : 1;
                return EndAt(move, part, startY, endY, out _);
            }
            foreach (var b in AnimatedBoxes())
            {
                var first = Advance(new ReplayState(), b, window, now);
                if (first == null)
                    continue;
                var cases = first.Steps.Where(x => x.Kind == ReplayKind.Call).SelectMany(x => new[] { (x.Key, 0.3), (x.Key, 0.7) })
                    .Concat(first.Steps.Where(x => x.Kind == ReplayKind.Fade).Select(x => (x.Key, 0.5))).ToList();
                foreach (var (key, part) in cases)
                    foreach (double by in new[] { 8.0, -8.0 })
                    {
                        var probe = Advance(new ReplayState(), b, window, now);
                        var step = probe?.Steps.FirstOrDefault(x => x.Key == key);
                        if (probe == null || step == null)
                            continue;
                        probe.Start = now - (step.At + part * step.Move);
                        if (Playing(probe, now) is not { } playing || playing.Step != step)
                            continue;
                        double before = EndNow(probe, playing);
                        for (int times = 1; times <= 2; times++)
                        {
                            int restartsBefore = probe.Restarts;
                            var moved = Advance(probe, b, new Rect(window.X, window.Y + by * times, window.Width, window.Height), now);
                            if (moved != null && moved.Restarts == restartsBefore && Playing(moved, now) is { } after && after.Step.Key == key)
                            {
                                kept++;
                                jump = Math.Max(jump, Math.Abs(EndNow(moved, after) - before));
                            }
                            else
                            {
                                restarted++;
                                break;
                            }
                        }
                    }
            }
            text.Append($"scroll test: {kept} moves went on, {restarted} started over, largest jump {jump.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} px\n");
            return text.ToString();
        }

        // Threads of one kind started by threads of another (CreateThread): an arrow between their roots.
        readonly List<(string Kind, int Count, string Site)> _selfStarts = new List<(string, int, string)>();

        sealed class Start
        {
            public string From = "", To = "";
            public int Count;
            public string Site = "";             // the own function that starts them, "" when not one
            public Box? FromBox, ToBox;
        }

        /// <summary>Forgets the places seen (another process).</summary>
        /// <summary>The kept places and boxes forgotten. newProgram: another process than before: also the thread kinds it had
        /// (kept as ended, with their starters and last endings) and their list; what the user chose in the workspace (picked
        /// boxes, their order, opened calls) stays, by name (after Wait for next start, a new program showed
        /// the threads of the one before as ended).</summary>
        public void Clear(bool newProgram = false)
        {
            _back.Clear();
            _forward.Clear();
            ClearSelection();
            if (newProgram)
            {
                _initExit = new List<InitExitCall>(); // the program before's
                _initExitCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                _kindAlive.Clear();
                _kindKept.Clear();
                _kindStarter.Clear();
                _lastEnding.Clear();
                _endpoints?.Close(); // its box was the program before's (it stayed open, empty)
                if (!_userPicked) // picked by the viewer, not the user: the new program's own are picked
                {
                    _picked.Clear();
                    _pickSeq.Clear();
                }
                Kinds = Array.Empty<KindInfo>();
                SearchKindMatches = new Dictionary<string, int>();
                KindsChanged?.Invoke(this, EventArgs.Empty);
            }
            _message = "Waiting for the first update…";
            _lastStory = null; // a rebuild before the first update: not the page before's
            _pick.IsOpen = false; // a Threads menu of the page before
            _pageStory = null;
            _renamesFollowed = 0; // counted per program: with as many renames as the one before, the new one's were not followed
            // The page before's boxes and scroll bars: they stayed, also to click on, until the first page.
            _boxes = new List<Box>();
            _roots = new List<Box>();
            _groups = new List<Group>();
            _startKids.Clear();
            UpdateBars();
            InvalidateVisual();
            _countsAt = default; // another process: its counts at once
            _countsRates = null;
            _boxScroll.Clear(); // another process: its boxes from their tops
            _rowOf.Clear(); // another process: its boxes in rows anew
            _boxScrollX.Clear();
            _boxSize.Clear();
            _heightKept.Clear();
            _keptBoxes.Clear(); // another process: its boxes built anew
            _replayStates.Clear(); // another process: no phase kept by a key
            _places.Clear();
            _ownBoxes.Clear();
            _ownNodes.Clear();
            _closed.Clear();
            _samples.Clear();
            _counts.Clear();
            _countsByPlace.Clear();
            _countsReference.Clear();
            _wasStep.Clear();
            _stepNow.Clear();
            _keptStarts.Clear();
            _firstShow = DateTime.MinValue;
            _lostAtStart = 0;
            _lostSamples.Clear();
        }

        /// <summary>The viewer's Reset: as just started. Everything kept is forgotten, also the picks of the workspace, what is
        /// opened, folded or hidden, the boxes' sizes, the search.</summary>
        public void Reset()
        {
            Search = "";
            _endpoints?.Close();
            Clear();
            _hiddenFunctions.Clear();
            _hiddenClasses.Clear();
            _names = new Dictionary<uint, string>();
            _initExit = new List<InitExitCall>(); // the init/exit calls come again too
            _initExitCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            _picked.Clear();
            _userPicked = false;
            _kindSeq.Clear();
            _pickSeq.Clear();
            _kindAlive.Clear();
            _kindKept.Clear();
            _kindStarter.Clear();
            _treeOpened.Clear();
            _treeFolded.Clear();
            _stubOpen.Clear();
            _idleOpen.Clear();
            _idleRootsOpen.Clear();
            _lastEnding.Clear();
            _expanded.Clear();
            _openedChains.Clear();
            _openedFrames.Clear();
            _foldedFrames.Clear();
            _levelSteps.Clear();
            Only = 0;
            Kinds = Array.Empty<KindInfo>();
            SearchKindMatches = new Dictionary<string, int>();
            KindsChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>The calls made since the last update are places too (not only where threads are at an update).</summary>
        public bool ShowCalls { get; set; } = true;

        /// <summary>Threads the runtime did not record: all its slots were taken when they started.</summary>
        public uint NotSeenThreads { get; set; }

        /// <summary>Calls the runtime could not count: no room in a thread's pair table (full, no memory for more, or crowded).</summary>
        public ulong NotCountedCalls { get; set; }

        /// <summary>The process's threads without recorded calls, by start function ("ntdll!TppWorkerThread ×2").</summary>
        public IReadOnlyList<string> QuietThreads { get; set; } = Array.Empty<string>();
        int QuietCount => QuietThreads.Sum(q => q.LastIndexOf(" ×", StringComparison.Ordinal) is int x && x > 0 && int.TryParse(q.Substring(x + 2), out int n) ? n : 1);
        private static Brush StartBrush => Theme.Cached("ParallelStacksView.StartBrush", () => Freeze(new SolidColorBrush(Theme.C(0x2E, 0x8B, 0x57))));
        private static Pen StartPen => Theme.Cached("ParallelStacksView.StartPen", () => Freeze(new Pen(StartBrush, 1.3) { DashStyle = DashStyles.Dash }));

        /// <summary>"record deeper" clicked at a row cut off at the recording depth: record more levels.</summary>
        public event Action? RecordDeeperRequested;

        /// <summary>For the thread explorer: "12 threads in 5 places".</summary>
        public static string Summary(StoryView story)
        {
            // From the stacks' node ids: also when the page's trees are not loaded (another page is shown).
            var stacks = story.CallTrees.Where(t => t.Threads > 0).SelectMany(t => t.PerThread).ToList();
            int places = stacks.Select(p => string.Join("/", p.Current)).Distinct().Count();
            return stacks.Count == 0 ? "no threads yet" : $"{stacks.Count} thread{(stacks.Count == 1 ? "" : "s")} in {places} place{(places == 1 ? "" : "s")}";
        }

        // ---- The thread overview: one small box per thread kind on top, the workspace below holds the boxes of the
        // kinds the user picked. Before any pick: the kinds of a small program (6 and fewer), else those with threads at work.

        /// <summary>A thread kind for the overview: its name, its threads, what they do now, who started them.</summary>
        public sealed class KindInfo
        {
            public string Kind = "", Title = "", Now = "", Module = "";
            public string? Starter;
            public int Threads, Waiting;
            public double CallRate; // calls per second of all its threads, library calls too
            public int State;   // 0 running, 1 only waiting, 2 stuck
            public bool Dead;   // its threads have ended (kept for a while): the overview's marker is red
            public bool Unseen; // a thread without a recorded call ("T 1234"): known only as the one that started others
            public int Seq;     // the order the kinds were first seen in: the overview keeps it (by thread count the boxes of a job that comes and goes jumped)
        }

        /// <summary>For test pictures: boxes without a pick (a small program's all, else those at work). Off: the workspace holds
        /// only what the user chose in the thread tree.</summary>
        public bool AutoPick { get; set; }
        public const int AutoKinds = 6;
        // A job whose threads end and start again every few seconds is not shown dead in between (the marker flipped blue/red).
        readonly Dictionary<string, string> _kindStarter = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly Dictionary<string, KindInfo> _kindKept = new Dictionary<string, KindInfo>(StringComparer.Ordinal);
        readonly Dictionary<string, DateTime> _kindAlive = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        bool RecentlyAlive(string kind, int threads)
        {
            if (threads > 0)
            {
                _kindAlive[kind] = DateTime.UtcNow;
                return true;
            }
            return _kindAlive.TryGetValue(kind, out var at) && (DateTime.UtcNow - at).TotalSeconds < 10;
        }
        readonly Dictionary<string, int> _kindSeq = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly HashSet<string> _picked = new HashSet<string>(StringComparer.Ordinal);
        bool _userPicked;
        // The order the kinds were picked in: the workspace lays their boxes left to right in it.
        readonly Dictionary<string, int> _pickSeq = new Dictionary<string, int>(StringComparer.Ordinal);

        // Where a kind's box goes in the workspace's order: as picked or moved; a thread's own box not moved yet right after
        // its kind's box (it had none: always last, and a box moved next to it stayed where it was).
        double Seq(string kind) =>
            _pickSeq.TryGetValue(kind, out int seq) ? seq
            : ThreadCallTree.IsSplitName(kind, out var whole, out uint id) && _pickSeq.TryGetValue(whole, out int of) ? of + 0.5 + id / 1e10
            : int.MaxValue;
        int _pickCounter;
        void AddPick(string kind)
        {
            if (_picked.Add(kind))
                _pickSeq[kind] = ++_pickCounter;
        }
        public IReadOnlyList<KindInfo> Kinds { get; private set; } = Array.Empty<KindInfo>();
        public IReadOnlyCollection<string> PickedKinds => _picked;
        /// <summary>Per kind the calls matching the search (also of kinds not shown): the overview marks them.</summary>
        public IReadOnlyDictionary<string, int> SearchKindMatches { get; private set; } = new Dictionary<string, int>();
        /// <summary>The kinds, the picked ones or the matches changed.</summary>
        public event EventHandler? KindsChanged;

        /// <summary>Every box shown (All boxes), or the kind picked.</summary>
        public bool IsPicked(string kind) => ShowIdle || _picked.Contains(kind) || ThreadCallTree.IsSplitName(kind, out var whole, out _) && _picked.Contains(whole);

        /// <summary>Whether a thread kind has a box on the page now (also only its threads' own ones).</summary>
        public bool HasBox(string kind) => MainBox(kind) != null;

        string? _linkedKind, _boxHoverKind;

        /// <summary>The mouse is over a box (its kind), or over none (null): the thread list lights its line.</summary>
        public event Action<string?>? BoxHovered;

        /// <summary>The thread list's line under the mouse (null: none): its box outlined.</summary>
        public void HighlightKind(string? kind)
        {
            if (kind == _linkedKind)
                return;
            _linkedKind = kind;
            DrawHover();
        }

        // Scroll just enough to see the box. In a small viewport keep the header in view.
        void RevealBox(Box box)
        {
            var area = box.Area;
            area.Inflate(12, 12);
            if (_scroller is { ViewportWidth: > 0, ViewportHeight: > 0 } scroll)
            {
                area.Width = Math.Min(area.Width, scroll.ViewportWidth);
                area.Height = Math.Min(area.Height, scroll.ViewportHeight);
            }
            BringIntoView(area);
        }

        public void RevealKind(string kind)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (MainBox(kind) is Box box)
                    RevealBox(box);
            }));
        }

        void HoverBox(string? kind)
        {
            if (kind == _boxHoverKind)
                return;
            _boxHoverKind = kind;
            BoxHovered?.Invoke(kind);
        }

        /// <summary>The user adds the kind's box to the workspace, or takes it out again.</summary>
        public void TogglePick(string kind)
        {
            if (ThreadCallTree.IsSplitName(kind, out var whole, out _))
                kind = whole; // a thread's own box: its kind's boxes go and come together
            _userPicked = true;
            if (_picked.Remove(kind))
                _revealPending = false; // a box closed: none comes by itself for the search any more (Enter goes on)
            else
                AddPick(kind);
            Rebuild();
        }

        /// <summary>A jump to a call of a kind (a link chip, a search): its box is added if it is not there.</summary>
        public void EnsurePicked(string kind)
        {
            kind = ThreadCallTree.WholeKind(kind); // a thread's own box: picked by itself, its line in the thread tree could not close it
            if (IsPicked(kind))
                return;
            _userPicked = true;
            AddPick(kind);
            Rebuild();
        }

        bool _inRebuild;

        void Rebuild()
        {
            _inRebuild = true;
            try
            {
                if (_lastStory != null)
                    Show(_lastStory);
            }
            finally
            {
                _inRebuild = false;
            }
            KindsChanged?.Invoke(this, EventArgs.Empty);
        }

        // What is kept per kind name follows a rename (StoryView.Renamed): the old name stayed in the left
        // pane as an ended kind without a tree, and a click on it showed nothing (modules: "Poll" next to "Poll [legacy]"
        // and "Poll [dbclient]").
        void FollowRenames(StoryView story)
        {
            if (story.Renames == _renamesFollowed)
                return;
            // Each once (all of them again at every new one: a box picked by its old name since went to the new one's).
            int more = (int)Math.Max(0, Math.Min(story.Renames - _renamesFollowed, story.Renamed.Count));
            _renamesFollowed = story.Renames;
            // Not one that threads have (again): the next thread that starts like the renamed one did.
            var shown = new HashSet<string>(story.CallTrees.Where(t => t.Threads > 0).Select(t => ThreadCallTree.WholeKind(t.Thread)));
            for (int i = story.Renamed.Count - more; i < story.Renamed.Count; i++)
            {
                var (old, now, threads) = story.Renamed[i];
                FollowCounts(old, now); // always: the counts are those of the calls so far, not of new threads with the old name
                if (!shown.Contains(old))
                    FollowRename(old, now);
                if (!threads)
                    FollowFunction(old, now);
            }
        }
        long _renamesFollowed;

        /// <summary>A thread kind has another name now (old, now): the thread tree's own notes follow.</summary>
        public event Action<string, string>? KindRenamed;

        // A name at the start of a path or key by its new one; a name that begins with it ("work" and "worker") is another.
        static string StartRenamed(string text, string old, string now) =>
            text.StartsWith(old, StringComparison.Ordinal) && (text.Length == old.Length || text[old.Length] is '|' or '/' ||
                string.CompareOrdinal(text, old.Length, ThreadCallTree.SplitMark, 0, ThreadCallTree.SplitMark.Length) == 0)
                ? now + text.Substring(old.Length) : text;

        // The calls' counts at the last page go to the kind's new name. Left there, a new thread with the old name seemed to
        // make no calls until it had made more than the one before.
        void FollowCounts(string old, string now)
        {
            if (_countsByPlace.TryGetValue(old, out var kept))
            {
                _countsByPlace.Remove(old);
                for (int i = 0; i < kept.Values.Length; i++)
                    if (kept.Values[i] >= 0)
                        _counts[(old, kept.Order[i].Key)] = new StrongBox<long>(kept.Values[i]);
            }
            foreach (var counts in new[] { _counts, _countsReference })
                foreach (var at in counts.Keys.Where(k => k.Kind == old).ToList())
                {
                    var moved = (now, StartRenamed(at.Key, old, now));
                    if (!counts.ContainsKey(moved))
                        counts[moved] = counts[at];
                    counts.Remove(at);
                }
        }

        // What is kept of a kind's boxes: a box's key is its kind's name with "tree:" or "idle:" before it, an own box's
        // "own:<kind>|<its call's path>" (OwnKey), a fold's its box's key and "|...". A call's path begins with the kind's name.
        void FollowBoxes(string old, string now)
        {
            string Renamed(string text) => StartRenamed(text, old, now);
            string KeyNow(string key)
            {
                int name = key.IndexOf(':') + 1;
                if (name == 0 || key.Substring(0, name) is not ("tree:" or "own:" or "idle:"))
                    return key;
                string kept = Renamed(key.Substring(name));
                int path = key[0] == 'o' ? kept.IndexOf('|') + 1 : 0;
                return key.Substring(0, name) + (path > 0 ? kept.Substring(0, path) + Renamed(kept.Substring(path)) : kept);
            }
            FollowKeys(KeyNow, o => (Renamed(o.Kind), Renamed(o.Key), o.Thread), Renamed);
        }

        // All that is kept by a box's key, by its new one.
        void FollowKeys(Func<string, string> KeyNow, Func<(string Kind, string Key, uint Thread), (string, string, uint)> ownNow, Func<string, string> nodeNow)
        {
            void Keys<T>(Dictionary<string, T> d)
            {
                foreach (string key in d.Keys.ToList())
                    if (KeyNow(key) is string moved && moved != key)
                    {
                        if (!d.ContainsKey(moved))
                            d[moved] = d[key];
                        d.Remove(key);
                    }
            }
            void Set(HashSet<string> set)
            {
                foreach (string key in set.ToList())
                    if (KeyNow(key) is string moved && moved != key)
                    {
                        set.Remove(key);
                        set.Add(moved);
                    }
            }
            foreach (var set in new[] { _expanded, _openedChains, _openedFrames, _foldedFrames, _idleOpen, _stubOpen, _treeOpened, _treeFolded, _dropped })
                Set(set);
            Keys(_rowOf);
            Keys(_boxScroll);
            Keys(_boxScrollX);
            Keys(_boxSize);
            Keys(_heightKept);
            Keys(_lastEnding);
            _levelSteps.Clear(); // (lists of keys: Collapse level's way back)
            var own = _ownBoxes.Select(ownNow).Distinct().ToList(); // (two of one name now: one box)
            _ownBoxes.Clear();
            _ownBoxes.AddRange(own);
            if (_splitPending is { Key: string pending } split)
                _splitPending = (split.Thread, split.Own, KeyNow(pending), split.At);
            FollowSelection(KeyNow, nodeNow);
            _foldVersion++;
        }

        // A function has another name: the paths of its calls, and of those below them.
        void FollowFunction(string old, string now)
        {
            string from = "/" + old, to = "/" + now;
            string PathNow(string path) // also a fold's key: "...|12/13" after it
            {
                for (int at = 0; (at = path.IndexOf(from, at, StringComparison.Ordinal)) >= 0; )
                {
                    int end = at + from.Length;
                    if (end == path.Length || path[end] is '/' or '|')
                    {
                        path = path.Substring(0, at) + to + path.Substring(end);
                        at += to.Length;
                    }
                    else
                        at++;
                }
                return path;
            }
            // An own box's key has its call's path after the kind.
            string KeyNow(string key) => key.StartsWith("own:", StringComparison.Ordinal) && key.IndexOf('|') is int bar && bar > 0
                ? key.Substring(0, bar + 1) + PathNow(key.Substring(bar + 1)) : key;
            FollowKeys(KeyNow, o => (o.Kind, PathNow(o.Key), o.Thread), PathNow);
        }

        void FollowRename(string old, string now)
        {
            FollowBoxes(old, now);
            KindRenamed?.Invoke(old, now);
            static void Move<T>(Dictionary<string, T> d, string old, string now)
            {
                if (d.TryGetValue(old, out var v))
                {
                    d.Remove(old);
                    if (!d.ContainsKey(now))
                        d[now] = v;
                }
            }
            if (_kindKept.TryGetValue(old, out var kept))
            {
                _kindKept.Remove(old);
                if (!_kindKept.ContainsKey(now))
                    _kindKept[now] = new KindInfo { Kind = now, Title = ViewText.Short(now), Module = kept.Module, Starter = kept.Starter, Now = kept.Now, Seq = kept.Seq };
            }
            Move(_kindAlive, old, now);
            Move(_kindSeq, old, now);
            Move(_pickSeq, old, now);
            Move(_kindStarter, old, now);
            if (_picked.Remove(old))
                _picked.Add(now);
            foreach (var k in _kindStarter.Where(s => s.Value == old).Select(s => s.Key).ToList())
                _kindStarter[k] = now;
            foreach (var k in _kindKept.Values.Where(k => k.Starter == old))
                k.Starter = now;
        }

        // The threads that started one of a known kind and ended (or may have: not known) get the kind they had, if any.
        static void EndedStarters(StoryView story, Dictionary<uint, string> kindOf, Func<string, string> kindName)
        {
            foreach (var s in story.ThreadStarts.Where(s => kindOf.ContainsKey(s.Key) && !kindOf.ContainsKey(s.Value.Creator)).ToList())
                if (s.Value.CreatorKind is string kind && (story.RunningThreads == null || story.HasEnded(s.Value.Creator)))
                    kindOf[s.Value.Creator] = kindName(kind);
        }

        // The threads that started one of a known kind and are there, with no recorded call of their own.
        static IEnumerable<uint> SilentStarters(StoryView story, Dictionary<uint, string> kindOf) =>
            story.ThreadStarts.Where(s => kindOf.ContainsKey(s.Key) && !kindOf.ContainsKey(s.Value.Creator) && !story.HasEnded(s.Value.Creator))
                .Select(s => s.Value.Creator).Distinct();

        void ForgetKind(string kind)
        {
            _kindKept.Remove(kind);
            _picked.Remove(kind);
            _pickSeq.Remove(kind);
            _kindStarter.Remove(kind);
            foreach (var started in _kindStarter.Where(s => s.Value == kind).Select(s => s.Key).ToList())
                _kindStarter.Remove(started);
            foreach (var started in _kindKept.Values.Where(k => k.Starter == kind))
                started.Starter = null;
        }

        void BuildKinds(StoryView story)
        {
            FollowRenames(story);
            // One entry per kind: a thread in its own box is one of its kind's threads there too (not an entry of its own).
            var placeKinds = new HashSet<string>(_places.Values.Select(p => ThreadCallTree.WholeKind(p.Kind)));
            var kindOf = new Dictionary<uint, string>();
            var list = new List<KindInfo>();
            foreach (var g in story.CallTrees.Where(t => t.HasTree).GroupBy(t => ThreadCallTree.WholeKind(t.Thread)))
            {
                var trees = g.ToList();
                int threads = trees.Sum(t => t.Threads);
                if (threads == 0 && !placeKinds.Contains(g.Key))
                    continue;
                var live = trees.SelectMany(t => t.PerThread).Where(t => t.ThreadId != 0).ToList();
                foreach (var t in live)
                    kindOf[t.ThreadId] = g.Key;
                // Where its threads are now: the most common innermost calls ("15 in mysql_select, 8 in mysql_insert"). Their
                // names by id: the update's index (all trees walked here on every page before).
                var where = trees.GroupBy(t => t.Thread).SelectMany(own =>
                    {
                        var names = Index(story).KindById.TryGetValue(own.Key, out var byId) ? byId : new Dictionary<int, CallTreeNode>();
                        return own.SelectMany(t => t.PerThread).Where(t => t.ThreadId != 0 && t.Current.Count > 0 && names.ContainsKey(t.Current[t.Current.Count - 1]))
                            .Select(t => t.WaitingNode != 0 && t.WaitingIn != null ? t.WaitingIn : names[t.Current[t.Current.Count - 1]].Function);
                    })
                    .GroupBy(function => function)
                    .OrderByDescending(x => x.Count()).Take(2).Select(x => $"{x.Count()} in {ViewText.Short(x.Key)}").ToList();
                list.Add(new KindInfo
                {
                    Kind = g.Key, Title = ViewText.Short(g.Key), Threads = threads, Module = trees[0].Module,
                    Dead = !RecentlyAlive(g.Key, threads) || ProgramEnded, // called always: it notes when the kind had threads
                    Waiting = live.Count(t => t.WaitingNode != 0),
                    State = live.Any(t => t.Stuck) ? 2 : live.Count > 0 && live.All(t => t.WaitingNode != 0) ? 1 : 0,
                    Now = story.Starting.Kind is string starting && g.Key == ThreadCallTree.WholeKind(starting) ? StartingNote : string.Join(", ", where),
                });
            }
            // A thread that started one of them and ended: of the kind it had (it was listed as a silent thread, "T 1234", for good).
            EndedStarters(story, kindOf, ThreadCallTree.WholeKind);
            // A thread that had no recorded call ("T 1234", below) made one: its kind is known now, the same thread. Left in
            // the list, it was there twice, once as ended (attached while Pong's main thread waited).
            foreach (var unseen in _kindKept.Values.Where(k => k.Unseen).ToList())
                foreach (var t in kindOf)
                    if (unseen.Kind == $"T {t.Key}")
                    {
                        FollowRename(unseen.Kind, t.Value);
                        break;
                    }
            // Threads that started others and made no recorded call (main, waiting): a kind of their own, as the page's box.
            foreach (uint creator in SilentStarters(story, kindOf))
                if (!kindOf.ContainsKey(creator) && !list.Any(k => k.Kind == $"T {creator}"))
                {
                    kindOf[creator] = $"T {creator}";
                    list.Add(new KindInfo { Kind = $"T {creator}", Title = _names.TryGetValue(creator, out var name) ? $"T {creator} {name}" : $"T {creator}", Now = "no call seen since the attach", State = 1, Threads = 1, Waiting = 1, Dead = ProgramEnded, Unseen = true });
                }
            // The main thread before main: on the page from the program's start, not once main runs.
            if (story.Starting.Thread is uint starts && starts != 0 && story.Starting.Kind == null && list.FirstOrDefault(k => k.Kind == $"T {starts}") is var startsAs)
            {
                if (startsAs == null)
                {
                    kindOf[starts] = $"T {starts}";
                    list.Add(startsAs = new KindInfo { Kind = $"T {starts}", Title = $"T {starts}", Threads = 1, Unseen = true });
                }
                startsAs.Now = "main thread, " + StartingNote;
                startsAs.State = 0;
            }
            if (story.ThreadStarts.Any(s => s.Value.Loading && kindOf.ContainsKey(s.Key)))
                list.Add(new KindInfo { Kind = LoaderKind, Title = "module loader", Now = "starts threads while a module loads", State = 1 });
            // A kind seen once stays in the overview (ended) when the page forgets its calls: the boxes of a job that comes
            // and goes appeared and disappeared.
            foreach (var k in list.Where(k => k.Kind != LoaderKind).ToList())
                _kindKept[k.Kind] = k;
            foreach (var old in _kindKept.Values.ToList())
                if (list.Any(k => k.Kind == old.Kind))
                    continue;
                else if (old.Unseen && uint.TryParse(old.Kind.Substring(2), out uint silent) && story.HasEnded(silent)) // nothing of it to keep
                    ForgetKind(old.Kind);
                else if (old.Unseen) // the threads it started are gone, not it: no end of it was seen
                    list.Add(new KindInfo { Kind = old.Kind, Title = old.Title, Now = old.Now, State = 1, Threads = 1, Waiting = 1, Dead = ProgramEnded, Unseen = true });
                else
                    list.Add(new KindInfo { Kind = old.Kind, Title = old.Title, Module = old.Module, Starter = old.Starter, Dead = !RecentlyAlive(old.Kind, 0) || ProgramEnded, Threads = 0, State = 0, Now = old.Now });
            // Who started the most of its threads.
            foreach (var k in list)
            {
                var starters = story.ThreadStarts.Where(s => kindOf.TryGetValue(s.Key, out var own) && own == k.Kind)
                    .Select(s => s.Value.Loading ? LoaderKind : kindOf.TryGetValue(s.Value.Creator, out var from) ? from : null)
                    .Where(from => from != null && from != k.Kind).GroupBy(from => from!).OrderByDescending(x => x.Count()).FirstOrDefault();
                // Who started it, also when its threads have ended and their starts are forgotten: a job started every few
                // seconds moved between its starter and the top of the tree.
                if (starters != null)
                    _kindStarter[k.Kind] = k.Starter = starters.Key;
                else if (_kindStarter.TryGetValue(k.Kind, out var known))
                    k.Starter = known;
            }
            foreach (var k in list)
            {
                if (!_kindSeq.TryGetValue(k.Kind, out int seq))
                    _kindSeq[k.Kind] = seq = _kindSeq.Count;
                k.Seq = seq;
                k.CallRate = RateOf(k.Kind, story);
            }
            Kinds = list;
            if (AutoPick && !_userPicked)
                foreach (var k in list.OrderByDescending(k => k.State == 2).ThenByDescending(k => k.State == 0).ThenByDescending(k => k.Threads))
                    if (!_picked.Contains(k.Kind) && (list.Count <= AutoKinds || k.State == 2 || _picked.Count < AutoKinds && k.Threads > 0 && k.State == 0))
                        AddPick(k.Kind);
            UpdateSearchKinds(story);
            if (_search.Length > 0)
                SearchChanged?.Invoke(this, EventArgs.Empty); // its status ("in 2 threads above") follows the kinds
        }

        void UpdateSearchKinds(StoryView? story)
        {
            // Only what can be a row in the thread's box, as it is built (TreeBox): a match in a hidden library or a hidden
            // function, or before main, opened a box without it.
            var found = new Dictionary<string, int>();
            var inLibraries = new Dictionary<string, int>();
            _searchHiddenFunctions = 0;
            if (_search.Length > 0 && story != null)
                foreach (var kind in story.CallTrees.Where(t => t.HasTree).GroupBy(t => t.Thread))
                {
                    int shown = 0, hidden = 0;
                    var trees = kind.ToList();
                    var initExitCall = IsInitExitCall(trees);
                    // inHidden: called by a hidden library (its calls of other libraries are hidden with it).
                    // below: a hidden function or class, or called by one (its matches were not told: "no match").
                    void Walk(CallTreeNode n, bool first, bool inHidden, bool below)
                    {
                        bool library = !first && n.IsLibrary && n.Os == OsKind.None && (inHidden || _hiddenLibraries.Contains(n.Library));
                        if (NameMatches(n))
                        {
                            if (below)
                                _searchHiddenFunctions += library ? 0 : 1; // (shown again, its library still hides it)
                            else if (library)
                                hidden++;
                            else
                                shown++;
                        }
                        foreach (var c in n.Calls)
                            if (!initExitCall(c))
                                Walk(c, false, library, below || IsHiddenFunction(c));
                    }
                    var leftOut = new List<CallTreeNode>();
                    var tops = Entries(trees, initExitCall, leftOut);
                    foreach (var top in tops)
                        Walk(top, tops.Count == 1, false, false);
                    foreach (var top in leftOut)
                        Walk(top, false, false, true);
                    // A thread in its own box: its matches are its kind's.
                    string whole = ThreadCallTree.WholeKind(kind.Key);
                    if (shown > 0)
                        found[whole] = (found.TryGetValue(whole, out int others) ? others : 0) + shown;
                    if (hidden > 0)
                        inLibraries[whole] = (inLibraries.TryGetValue(whole, out int more) ? more : 0) + hidden;
                }
            if (!_searchInLibraries && found.Count == 0 && inLibraries.Count > 0)
            {
                _searchInLibraries = true; // the name is in hidden libraries only: its rows shown, for this search
                _librariesVersion++;
            }
            _searchLibraryRows = inLibraries.Values.Sum();
            if (_searchInLibraries)
                foreach (var kv in inLibraries)
                    found[kv.Key] = (found.TryGetValue(kv.Key, out int before) ? before : 0) + kv.Value;
            SearchKindMatches = found;
        }

        // What ran outside the entry (the global objects' constructors before main, their destructors after it) is in
        // "before/after main", not in the box: unless a thread is in it now, or the entry is a callback (a pool thread's
        // other callbacks). Also a global object's constructor or destructor wherever it is found.
        static Func<CallTreeNode, bool> IsInitExitCall(List<ThreadCallTree> trees)
        {
            var onNow = new HashSet<int>(trees.SelectMany(t => t.PerThread).SelectMany(x => x.Current));
            bool HasNow(CallTreeNode n) => onNow.Contains(n.Id) || n.Calls.Any(HasNow);
            var callbackKind = trees.Any(t => !t.Root.NoFunction && !double.IsNaN(t.Root.AverageMs) && t.Root.Count >= 2);
            return c => (c.Key.IndexOf("/[before]/", StringComparison.Ordinal) >= 0 || !callbackKind && c.Key.IndexOf("/[outside]/", StringComparison.Ordinal) >= 0 || IsStaticInit(c.Function)) && !HasNow(c);
        }

        // The calls a kind's box starts with (without a function above them).
        List<CallTreeNode> Entries(List<ThreadCallTree> trees, Func<CallTreeNode, bool> initExitCall, List<CallTreeNode>? leftOut = null)
        {
            var tops = trees.SelectMany(t => t.Root.NoFunction ? (IEnumerable<CallTreeNode>)t.Root.Calls : new[] { t.Root }).ToList();
            if (tops.Count > 1)
                tops = tops.Where(n => !initExitCall(n)).ToList(); // the thread's own entry stays, whatever it is called
            if (tops.Count > 1 && tops.Any(n => !IsHiddenFunction(n))) // several entries (a pool's callbacks): the hidden ones out, the box has one
            {
                leftOut?.AddRange(tops.Where(IsHiddenFunction));
                tops = tops.Where(n => !IsHiddenFunction(n)).ToList();
            }
            return tops;
        }

        // Each live thread with its frames: the node ids of its stack in its kind's merged tree (frames
        // above the entry, and not recorded ones, are not there).
        static IEnumerable<ThreadNow> Threads(StoryView story)
        {
            foreach (var t in story.CallTrees.Where(t => t.Threads > 0 && t.HasTree))
            {
                var nodes = new Dictionary<int, CallTreeNode>();
                void Index(CallTreeNode n)
                {
                    if (n.Id != 0)
                        nodes[n.Id] = n;
                    foreach (var c in n.Calls)
                        Index(c);
                }
                Index(t.Root);
                foreach (var p in t.PerThread)
                {
                    // No frames: outside the recorded code (a pool thread between callbacks).
                    var frames = p.Current.Where(nodes.ContainsKey).Select(id => nodes[id]).ToList();
                    // Running inside library code (sleep_until, std::string, ...) or a short own helper (a
                    // RAII lock's constructor): shown at the function it is in, else every passing
                    // moment there would be a place of its own.
                    while (frames.Count > 1 && frames[frames.Count - 1].Os == OsKind.None &&
                        (frames[frames.Count - 1].IsLibrary || IsShort(frames[frames.Count - 1])))
                        frames.RemoveAt(frames.Count - 1);
                    yield return new ThreadNow { Id = p.ThreadId, Kind = t.Thread, Frames = frames, Status = p };
                }
            }
        }

        // The libraries whose code is not shown (by FunctionInfo.LibraryName): their frames are left
        // out of every stack. What they call that is the program's own, and the OS calls, stay, under
        // the function that called into the library. A stack's first frame stays (a thread that runs
        // library code only keeps its box).
        readonly HashSet<string> _hiddenLibraries = new HashSet<string>(StringComparer.Ordinal);

        // A row of a hidden library's function: not shown (what it calls under the row that called it).
        // Not the box's first frame (its name), nor a row with an OS call (where a wait is).
        // Nor one the search shows (its name is in hidden libraries only).
        bool RowHiddenByLibrary(Box b, int index, Leaf? leaf) => RowOfHiddenLibrary(b, index, leaf) && !(_searchInLibraries && RowNamed(b, index, leaf));

        bool RowOfHiddenLibrary(Box b, int index, Leaf? leaf)
        {
            if (_hiddenLibraries.Count == 0 || leaf == null && index == 0)
                return false;
            var node = leaf == null ? b.Frames[index] : leaf.More > 0 || leaf.Name.Length > 0 ? null : leaf.Chain.Count > 0 ? leaf.Chain[0] : leaf.Node;
            return node != null && node.IsLibrary && node.Os == OsKind.None && _hiddenLibraries.Contains(node.Library);
        }

        /// <summary>
        /// Hides the rows of these libraries' functions (all others are shown). The boxes stay as they
        /// are (left out of the stacks, a library's frames made boxes that differed only in them one).
        /// </summary>
        public void SetHiddenLibraries(IEnumerable<string> libraries)
        {
            _hiddenLibraries.Clear();
            _hiddenLibraries.UnionWith(libraries);
            _librariesVersion++; // the fold bases' rows hidden with their library anew
            if (_search.Length > 0)
            {
                UpdateSearchKinds(_pageStory); // which matches can be shown
                KindsChanged?.Invoke(this, EventArgs.Empty);
            }
            Layout();
            InvalidateMeasure();
            InvalidateVisual();
        }

        /// <summary>The libraries in the call trees, with how many of their functions are called, by name.</summary>
        public static IReadOnlyList<(string Name, int Functions)> Libraries(StoryView story)
        {
            var functions = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            void Walk(CallTreeNode n)
            {
                if (n.Library.Length > 0)
                {
                    if (!functions.TryGetValue(n.Library, out var set))
                        functions[n.Library] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(n.Function);
                }
                foreach (var c in n.Calls)
                    Walk(c);
            }
            foreach (var t in story.CallTrees.Where(t => t.HasTree))
                Walk(t.Root);
            return functions.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv => (kv.Key, kv.Value.Count)).ToList();
        }

        // Per thread kind: calls without a row (its tree full), in red in its boxes' headers (the All threads page had it; gone
        // with it, only the saved text said so).
        Dictionary<string, long> _notShown = new Dictionary<string, long>(StringComparer.Ordinal);

        /// <summary>Per thread kind: calls without a row (its tree full), whether its box is open or not (the status bar's
        /// warning).</summary>
        public IReadOnlyDictionary<string, long> NotShownByKind => _notShown;

        // What ran before and after main (InitExit), per module its count: a button in the module's header.
        List<InitExitCall> _initExit = new List<InitExitCall>();
        Dictionary<string, int> _initExitCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        readonly List<(Rect Area, string Module)> _initButtons = new List<(Rect, string)>();

        /// <summary>The calls before and after main, as of the last update.</summary>
        public List<InitExitCall> InitExitCalls => _initExit;

        /// <summary>The init/exit calls collected anew (each page update, also in a rebuild): an open window follows.</summary>
        public event EventHandler? InitExitChanged;

        /// <summary>A module's "before/after main" button was clicked (its name).</summary>
        public event Action<string?>? InitExitRequested;

        /// <summary>Per module its calls before/after main and the ones worth a look (the thread tree's entries under main).</summary>
        public IReadOnlyList<(string Module, int Count, int Marked)> InitExitModules =>
            _initExitCount.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => (kv.Key, kv.Value, _initExit.Count(c => string.Equals(InitExit.ModuleKey(c.Module), kv.Key, StringComparison.OrdinalIgnoreCase) && c.Notable))).ToList();

        /// <summary>A module's before/after main window (from the thread tree).</summary>
        public void OpenInitExit(string? module) => InitExitRequested?.Invoke(module);

        /// <summary>
        /// The calls' nodes of an update by kind and path (what the rows show of them: counts, how long ago): made on any
        /// thread (the published trees do not change), for ShowNumbers. As Show numbers them: the last of a path wins.
        /// </summary>
        public static Dictionary<(string Kind, string Key), CallTreeNode> NodesByKey(StoryView story) => Index(story).Nodes; // with the shapes (PageShape.cs)

        /// <summary>
        /// A newer update's numbers on the boxes as they are (step c of the responsive page): the rows' counts
        /// and times from its nodes (by kind and path, as drawn: Current), the rows, folds and layout of the last page kept.
        /// A page built from an update took seconds for a large program (Godot's main thread: 200,000 rows) and came every
        /// 13 s; this is a swap and a redraw. A rebuild (a click on a fold) takes this update too.
        /// </summary>
        public void ShowNumbers(StoryView story, Dictionary<(string Kind, string Key), CallTreeNode> nodes)
        {
            _lastStory = story; // a rebuild takes it (not the page's older one: its numbers went back)
            _current = nodes;
            foreach (var own in _ownBoxes.Where(o => _ownNodes.ContainsKey(OwnKey(o.Kind, o.Key, o.Thread))))
                if (nodes.TryGetValue((own.Kind, own.Key), out var all) && OwnNode(story, own, all, out _) is CallTreeNode top)
                    NoteOwnNodes(OwnKey(own.Kind, own.Key, own.Thread), top);
            NewCounts();
            InvalidateVisual();
            NumbersShown?.Invoke();
        }

        /// <summary>The page's numbers changed without a layout (the I/O panel's counts follow).</summary>
        internal event Action? NumbersShown;

        public void Show(StoryView story) => Show(story, true);

        /// <summary>
        /// An update on a replay's way to the moment shown: what the next page builds on (the threads' places, the counts
        /// they grew from, when they were seen), not the page itself (its boxes, layout, drawing: no one sees it). Each
        /// update on the way built and laid out a whole page: 12 s of a 600 s jump's 65. Live
        /// builds a page only when the window has time too (a newer update takes a waiting one's place).
        /// </summary>
        public void Note(StoryView story) => Show(story, false);

        void Show(StoryView story, bool page)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var pageCost = PageCost.Start();
            _lastStory = story;
            FollowRenames(story); // before what is kept by name is used
            if (page)
            {
                _pageStory = story;
                _linksAt.Clear();
                _linksVersion++;
                foreach (var l in story.CallTreeLinks.Where(l => l.FromThread != l.ToThread))
                {
                    AddLink((l.FromThread, l.FromNode), l);
                    AddLink((l.ToThread, l.ToNode), l);
                }
            }
            void AddLink((string, int) at, CallTreeLink l)
            {
                if (!_linksAt.TryGetValue(at, out var list))
                    _linksAt[at] = list = new List<CallTreeLink>();
                list.Add(l);
            }
            long placesAt = Perf.Now;
            void PlacesPart(string name)
            {
                Perf.AddTicks("places: " + name, Perf.Now - placesAt);
                placesAt = Perf.Now;
            }
            PlacesPart("links");
            if (page) // the page's texts; a noted update has no page
            {
                _initExit = InitExit.Collect(story);
                _initExitCount = InitExit.CountByModule(_initExit);
                if (InitExitChanged != null)
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => InitExitChanged?.Invoke(this, EventArgs.Empty)));
                _updateText = $"update {story.UpdateMs:N0} ms ({story.Timing})";
                if (!_inRebuild)
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
                    {
                        NewCounts();
                        KindsChanged?.Invoke(this, EventArgs.Empty);
                    }));
                _lostEvents = story.LostEvents;
                _behindText = $"the page behind the program: {story.BehindMs:N0} ms, events waiting {story.EventsWaiting:N0}; " +
                    $"events left out (their thread's kind not known): {story.UnknownKindEvents:N0}" +
                    (story.StartupOnlyEvents > 0 ? $"; of threads that ran only start-up code (no kind): {story.StartupOnlyEvents:N0}" : "") +
                    (story.HeldEvents > 0 ? $"; held for their thread's kind: {story.HeldEvents:N0}" : "") +
                    (story.WakesTooLate > 0 ? $"; signals and waits read too late to tell who woke whom: {story.WakesTooLate:N0}" : "");
                _mutedText = story.MutedMax > 0 ? $"; functions muted (too hot to record): {story.Muted} of at most {story.MutedMax}" : "";
                _lostByKind = story.LostByKind;
                ViewClock.StateAt = story.StateAt;
                _notShown = story.CallTrees.Where(t => t.NotShown > 0).GroupBy(t => t.Thread).ToDictionary(g => g.Key, g => g.Sum(t => t.NotShown), StringComparer.Ordinal);
                _startNote = story.StartNote;
                _topEvents = story.TopEvents;
                // When they were lost (for the text): in the first LostStartSeconds of the page, and lately.
                var at = DateTime.Now;
                if (_firstShow == DateTime.MinValue)
                    _firstShow = at;
                if ((at - _firstShow).TotalSeconds <= LostStartSeconds)
                    _lostAtStart = _lostEvents;
                _lostSamples.Enqueue((at, _lostEvents));
                while (_lostSamples.Count > 1 && (at - _lostSamples.Peek().At).TotalSeconds > LostRecentSeconds)
                    _lostSamples.Dequeue();
            }
            PlacesPart("init/exit, texts");
            // Made on the poll thread with the update's index; copies (a rebuild shows the same update again).
            var threads = Index(story).ThreadsNow.Select(t => new ThreadNow { Id = t.Id, Kind = t.Kind, Frames = t.Frames.ToList(), Status = t.Status }).ToList();
            PlacesPart("threads");
            NotePickedNodes(story);
            var now = DateTime.Now;
            // A kind with one thread: its calls between updates are that thread's.
            var single = story.CallTrees.Where(t => t.Threads == 1 && t.PerThread.Count == 1).GroupBy(t => t.Thread).ToDictionary(g => g.Key, g => g.First().PerThread[0].ThreadId);

            // The places threads are in now; the ones seen lately stay (their frames from the last time).
            foreach (var p in _places.Values)
                p.Now.Clear();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var t in threads)
            {
                // A thread in a global object's constructor (a pool worker's thread_local ones at its start): not a
                // place (before/after main lists it, marked "a thread is here now").
                if (t.Frames.Count > 0 && IsStaticInit(t.Frames[0].Function))
                    continue;
                string key = PlaceKey(t.Kind, t.Frames);
                if (!_places.TryGetValue(key, out var place))
                    _places[key] = place = new Place { Key = key, Kind = t.Kind };
                place.Frames = t.Frames;
                place.Now.Add(t);
                place.LastSeen = now;
                place.Seen[t.Id] = now;
                counts[key] = counts.TryGetValue(key, out int n) ? n + 1 : 1;
            }
            // The calls since the last update: on each path whose count grew, the deepest OS call (I/O,
            // wait, signal, thread start) or own function of ShortCallMs or more (where the time goes),
            // with its path from the entry; not library leaves, short own helpers, the hidden calls.
            // The first own frame on a thread came from outside the program's own code: the entry when
            // it returns (a C callback a library or the thread pool calls on its thread), and the calls
            // outside the entry (other callbacks on such a thread). A place however short, else nothing
            // would show that the callback runs; the calls outside the entry with a path of their own
            // (the entry did not call them).
            PlacesPart("thread places");
            _hidden.Reload();
            // The places of the calls by their last frame: a place made in a passing state is gone when
            // its call is made again and no longer counts (a pool thread's first condition_variable::wait,
            // not returned yet at the first update, looked like an event loop: its predicate was a
            // handler, a place for ten minutes; a sort running during an update, its comparator).
            var byLeaf = _places.Values.Where(p => p.Frames.Count > 0).GroupBy(p => p.Frames[p.Frames.Count - 1].Id)
                .ToDictionary(g => g.Key, g => g.ToList());
            // The counts at the last page by place where a kind's shape is the same (else by path, recorded by place for the
            // next page).
            var pageIndex = Index(story);
            var byPlace = new Dictionary<string, long[]>(StringComparer.Ordinal);
            var recordPlaces = new Dictionary<string, long[]>(StringComparer.Ordinal);
            foreach (var kv in pageIndex.Order)
            {
                pageIndex.Shapes.TryGetValue(kv.Key, out long kindShape);
                if (_countsByPlace.TryGetValue(kv.Key, out var kept) && kept.Shape == kindShape && kept.Values.Length == kv.Value.Count)
                {
                    byPlace[kv.Key] = kept.Values;
                    continue;
                }
                if (kept.Values != null)
                    for (int i = 0; i < kept.Values.Length; i++) // back into the paths' counts
                        if (kept.Values[i] >= 0)
                        {
                            var pathKey = (kv.Key, kept.Order[i].Key);
                            if (_counts.TryGetValue(pathKey, out var box))
                                box.Value = kept.Values[i];
                            else
                                _counts[pathKey] = new StrongBox<long>(kept.Values[i]);
                        }
                var record = new long[kv.Value.Count];
                for (int i = 0; i < record.Length; i++)
                    record[i] = -1;
                recordPlaces[kv.Key] = record;
                _countsByPlace[kv.Key] = (kindShape, record, kv.Value);
            }
            // Also a kind whose threads have all ended: a thread that ran between two updates (or before the
            // first: a program of 200 ms, its dll's thread started and stopped in it) had no box at all.
            foreach (var t in story.CallTrees.Where(t => t.HasTree))
            {
                var path = new List<CallTreeNode>();
                // This kind's counts by place (fast) or by path (recorded by place too); a call's place: its tree's start,
                // each call after its caller, its calls one after another (the order's ends).
                byPlace.TryGetValue(t.Thread, out var countsAt);
                recordPlaces.TryGetValue(t.Thread, out var recordAt);
                pageIndex.Ends.TryGetValue(t.Thread, out var ends);
                pageIndex.Slots.TryGetValue(t.Thread, out var slots);
                pageIndex.StaticInit.TryGetValue(t.Thread, out var staticInit);
                bool StaticInit(CallTreeNode n, int at) => staticInit != null && at >= 0 && at < staticInit.Length ? staticInit[at] : IsStaticInit(n.Function);
                int start = pageIndex.TreeStart.TryGetValue(t, out int s0) && ends != null && slots != null ? s0 : -1;
                if (start < 0)
                    countsAt = recordAt = null; // not in the index: by path only
                // Its entry returned: a callback, not a thread function. Not an entry called once (main:
                // what runs on its thread after it are the global objects' destructors and the exit, a
                // box each, however short; a small test program's page was full of them).
                bool callbacks = !double.IsNaN(t.Root.AverageMs) && t.Root.Count >= 2;
                // In a call outside the entry (before it: global objects' constructors; after it), the
                // ids on a thread's stack now: a call there not on one is over, also with its time not
                // known (its start not recorded: the program's first call, made while it waited for
                // the viewer; it was taken for a long call, a box of its own).
                bool outside = false;
                bool callbacksOfKind = callbacks;
                var onStackNow = new HashSet<int>(t.PerThread.SelectMany(p => p.Current));
                int level = 0; // levels of own calls with alternatives between the nearest handler or callback on the path and here, plus one (0: none)
                bool Visit(CallTreeNode n, int ord) // whether n or a call below it was called and counts as a place (ord: its place in Order)
                {
                    // A global object's constructor and what it calls (a pool worker's thread_local ones): no places.
                    if (StaticInit(n, ord))
                        return false;
                    // Only on a thread whose entry returns (a callback a library or the pool calls); on a
                    // thread function that runs forever a call outside its entry is a gap's (events lost).
                    bool called = path.Count == 0 && callbacks;
                    bool handler = IsHandler(n);
                    // What a handler or callback does is the program's work (processing a socket's data):
                    // its own calls are places however short, rows of its box (steps, or ways of their own),
                    // down to HandlerLevels of alternatives below it (deeper ones only as long or OS calls, as
                    // anywhere: a decoder's small functions, four levels of four ways each, made a page
                    // 38,000 px wide). A function that calls one own function is no level: a chain costs no
                    // room (in a real program writeCallback → … → Callbacks::Callback → Listener::Callback →
                    // Sink::Callback, five levels: the user's callbacks were cut off after the third).
                    int mine = level;
                    // Not a wait's predicate (condition_variable::wait calls it back, it returns at once):
                    // no work of the handler (a loop's Log() blocking on a full queue showed its lambda).
                    bool predicate = path.Count > 0 && path[path.Count - 1].IsLibrary && path[path.Count - 1].Function.Contains("ondition_variable");
                    bool within = mine >= 1 && mine <= HandlerLevels && !predicate;
                    bool own = !n.IsLibrary && n.Os == OsKind.None;
                    bool branches = false; // two own calls or more (without a lambda and a count of all: every node, every page)
                    for (int i = 0, own2 = 0; i < n.Calls.Count && !branches; i++)
                        if (n.Calls[i] is var c2 && c2.Id != 0 && !c2.IsLibrary && c2.Os == OsKind.None)
                            branches = ++own2 > 1;
                    level = own && (called || handler) ? 1 : own && mine >= 1 ? mine + (branches ? 1 : 0) : mine;
                    path.Add(n);
                    bool below = false;
                    int callAt = ord >= 0 ? ord + 1 : -1; // its first call's place, then the place after each call's
                    foreach (var c in n.Calls)
                    {
                        int cAt = callAt;
                        if (callAt >= 0 && ends != null)
                            callAt = callAt < ends.Length ? ends[callAt] : -1;
                        if (n == t.Root && (c.Key.StartsWith(t.Thread + "/[outside]/", StringComparison.Ordinal) || c.Key.StartsWith(t.Thread + "/[before]/", StringComparison.Ordinal)))
                        {
                            var entry = path[0];
                            path.Clear();
                            bool was = callbacks;
                            int wasLevel = level;
                            callbacks &= c.Key.StartsWith(t.Thread + "/[outside]/", StringComparison.Ordinal); // code before the entry: no callback
                            level = 0;
                            bool wasOutside = outside;
                            outside = true;
                            Visit(c, cAt);
                            outside = wasOutside;
                            callbacks = was;
                            level = wasLevel;
                            path.Add(entry);
                        }
                        else
                            below |= Visit(c, cAt);
                    }
                    path.RemoveAt(path.Count - 1);
                    level = mine;
                    if (n.Id == 0)
                        return below;
                    // A call not seen before counts from 0: calls made before the page's first update (a
                    // connect at a thread's start, recorded since the program's start) are places too.
                    bool grew;
                    int slot = ord >= 0 && slots != null && ord < slots.Length ? slots[ord] : -1; // its path's
                    if (countsAt != null && slot >= 0 && slot < countsAt.Length)
                    {
                        grew = n.Count > Math.Max(0, countsAt[slot]);
                        countsAt[slot] = n.Count;
                    }
                    else
                    {
                        var key = (t.Thread, n.Key);
                        if (!_counts.TryGetValue(key, out var before))
                            _counts[key] = before = new StrongBox<long>(0);
                        grew = n.Count > before.Value;
                        before.Value = n.Count;
                        if (recordAt != null && slot >= 0 && slot < recordAt.Length)
                            recordAt[slot] = n.Count;
                    }
                    // Not a muted function with nothing shown below it whose count here is a guess (the
                    // runtime counts a pair in all its places together; muted after a few calls, the
                    // split by the calls recorded was "x8", or "x0" under another muted one). One
                    // muted after thousands of recorded calls stays (its count is told), and one on
                    // the way to a call that is shown, as a frame.
                    bool unknownOver = outside && double.IsNaN(n.AverageMs) && !onStackNow.Contains(n.Id);
                    // Outside an entry called once (main): the global objects' constructors and destructors,
                    // listed in "before/after main" of their module; on the page only where a thread is now.
                    // Also a static initializer or exit destructor found before main is known (the first updates of a program
                    // that starts under the viewer): by its name, so its box is not made and kept for good.
                    bool initExit = outside && !callbacksOfKind || StaticInit(n, ord);
                    if (s_verifyCounts) // THREADINSIGHT_VERIFY_COUNTS: against a reference by path of its own, every page
                    {
                        var key = (t.Thread, n.Key);
                        if (!_countsReference.TryGetValue(key, out var reference))
                            _countsReference[key] = reference = new StrongBox<long>(0);
                        if ((n.Count > reference.Value) != grew)
                            _countsMismatches++;
                        reference.Value = n.Count;
                    }
                    bool counts = !initExit && grew && (n.Os != OsKind.None || !n.IsLibrary && (called || handler || within || !IsShort(n) && !unknownOver)) && !_hidden.Contains(n.Function) &&
                        !(n.MutedGuess && !below);
                    // No thread in it now or lately: a place where threads stand stays.
                    if (grew && !counts && byLeaf.TryGetValue(n.Id, out var passed))
                        foreach (var p in passed.Where(p => p.Now.Count == 0 && _samples.All(s => !s.Counts.ContainsKey(p.Key))))
                            _places.Remove(p.Key);

                    if (counts && !below && ShowCalls)
                    {
                        var frames = path.Append(n).ToList();
                        string placeKey = PlaceKey(t.Thread, frames);
                        if (!_places.TryGetValue(placeKey, out var place))
                            _places[placeKey] = place = new Place { Key = placeKey, Kind = t.Thread, Frames = frames };
                        if (place.Now.Count == 0)
                            place.Frames = frames;
                        // When the call was made (not this update: a call before the first one has its age).
                        var at = double.IsNaN(n.LastAgoMs) ? now : now - TimeSpan.FromMilliseconds(Math.Max(0, n.LastAgoMs));
                        if (at > place.LastSeen)
                            place.LastSeen = at;
                        if (single.TryGetValue(t.Thread, out uint only))
                            place.Seen[only] = place.Seen.TryGetValue(only, out var seen) && seen > at ? seen : at;
                    }
                    return below || counts;
                }
                // A handler of the thread's event loop (asio's: timerCallback, writeCallback) is a place
                // however short: only library code between it and the program's own frame below it (the
                // entry, or own frames on the way to the loop: Device::Run → Loop → io_context::run),
                // and among it a call that has not returned yet (io_context::run, the loop). Not an own
                // function a library calls for own code and returns (a condition_variable::wait
                // predicate, a constructor in vector::emplace_back), nor the own helpers (a RAII lock, a
                // getter): an own function calls those.
                // The same for the program's own loop: a call its own function that has not returned (a
                // thread's while (!stop), a cycle in main) makes again and again, however short (the
                // loop's account(), Cycle(): only calls with an OS call below them or of 1 ms were shown).
                bool IsHandler(CallTreeNode n)
                {
                    if (n.IsLibrary || n.Os != OsKind.None || path.Count == 0)
                        return false;
                    var caller = path[path.Count - 1];
                    if (!caller.IsLibrary && caller.Os == OsKind.None && caller.Id != 0 && n.Count >= 2 && double.IsNaN(caller.AverageMs) && !caller.Returned)
                        return true;
                    if (!caller.IsLibrary || caller.Os != OsKind.None)
                        return false;
                    int ownBelow = path.FindLastIndex(f => !f.IsLibrary || f.Os != OsKind.None);
                    // The frames above the last own one (path[0]: the entry, or a library frame), all library frames (so
                    // they are by FindLastIndex). The loop among them: a call that has not returned, also one started before
                    // the recording (attached later: io_context::run has no counted call, its count is 0; before, its
                    // handlers were no handlers then, their short calls not shown). By index: no list per call.
                    for (int i = Math.Max(1, ownBelow + 1); i < path.Count; i++)
                        if (double.IsNaN(path[i].AverageMs) && !path[i].Returned)
                            return true;
                    return false;
                }
                if (t.Root.NoFunction) // a thread without own entry: its calls from the top, the root is no call
                {
                    int callAt = start < 0 ? -1 : start + 1;
                    foreach (var c in t.Root.Calls)
                    {
                        // Each top call that returned is a callback (the Windows thread pool's threads: their callbacks,
                        // the pool calls them; no callback was a place, the box was gone while its threads waited).
                        callbacks = !double.IsNaN(c.AverageMs) && c.Count >= 2;
                        Visit(c, callAt);
                        callAt = callAt >= 0 && callAt < ends!.Length ? ends[callAt] : -1;
                    }
                }
                else
                    Visit(t.Root, start);
            }
            PlacesPart("calls since the last update (walk)");
            if (s_verifyCounts)
                try
                {
                    System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "threadinsight-verify-counts.log"),
                        $"{DateTime.Now:HH:mm:ss.fff} by place {byPlace.Count} kinds, by path {recordPlaces.Count}: {_countsMismatches} differences{Environment.NewLine}");
                    _countsMismatches = 0;
                }
                catch (System.IO.IOException)
                {
                }
            // A thread kind that is gone (it was renamed: its entry function's name came later).
            var kinds = new HashSet<string>(story.CallTrees.Select(t => t.Thread), StringComparer.Ordinal);
            // Kept until closed (the box's ×); only a kind that is gone takes its places with it.
            foreach (var gone in _places.Values.Where(p => !kinds.Contains(p.Kind)).Select(p => p.Key).ToList())
                _places.Remove(gone);
            foreach (string closed in _closed) // closed while nothing was live
                _places.Remove(closed);
            // A place kept from an earlier update (its last call a while ago) has the nodes of then, with
            // their counts of then. In a way with current places a frame's calls came from one of them:
            // a read handler's 13 calls of its first second, not its 11,651 since, and each row of it
            // "< 1 %" of the calls. This update's nodes for all of them (a place is a path of node ids).
            // For the page only (a noted update's are replaced by the next page's).
            var current = Index(story).LastById; // made on the poll thread
            if (page)
                foreach (var p in _places.Values)
                    if (p.Frames.Any(f => f.Id != 0 && current.TryGetValue(f.Id, out var c) && c != f))
                        p.Frames = p.Frames.Select(f => f.Id != 0 && current.TryGetValue(f.Id, out var c) ? c : f).ToList();
            // A thread that has ended leaves the labels (thousands of short-lived threads would pile up).
            var alive = new HashSet<uint>(story.CallTrees.SelectMany(t => t.PerThread).Select(p => p.ThreadId));
            // So does a thread now in a box of its own, in its kind's box ("Threads: 2" with one of them gone).
            var inOwnBox = new HashSet<(string Kind, uint Id)>(story.CallTrees.Where(t => t.SplitOf != null).Select(t => (t.SplitOf!, t.ThreadId)));
            foreach (var p in _places.Values)
                foreach (uint id in p.Seen.Where(x => (now - x.Value).TotalSeconds > KeepSeconds || !alive.Contains(x.Key) || inOwnBox.Contains((p.Kind, x.Key))).Select(x => x.Key).ToList())
                    p.Seen.Remove(id);
            if (_only != 0 && (!alive.Contains(_only) || inOwnBox.Any(x => x.Id == _only)))
                Only = 0; // the picked thread has ended, or is in a box of its own now
            _samples.Enqueue((now, counts));
            while (_samples.Count > 1 && (now - _samples.Peek().At).TotalSeconds > AverageSeconds)
                _samples.Dequeue();
            // The page's (a replay's way to a moment notes hundreds of updates a second: each place summed over all of them for
            // each, 10 s of a 600 s jump).
            if (page)
                foreach (var p in _places.Values)
                    p.Average = _samples.Sum(x => x.Counts.TryGetValue(p.Key, out int c) ? c : 0) / (double)_samples.Count;

            PlacesPart("current nodes, seen, averages");
            if (!page)
                return; // noted: the places for the next page, no page now
            var kindThreads = story.CallTrees.GroupBy(t => t.Thread).ToDictionary(g => g.Key, g => g.Sum(t => t.Threads));
            _names = story.CallTrees.SelectMany(t => t.PerThread).Where(p => p.Name != null).GroupBy(p => p.ThreadId).ToDictionary(g => g.Key, g => g.First().Name!);
            var kindThread = story.CallTrees.Where(t => t.Threads == 1 && t.PerThread.Count == 1).GroupBy(t => t.Thread).ToDictionary(g => g.Key, g => g.First().PerThread[0].ThreadId);
            BuildKinds(story);
            var places = _places.Values.Where(p => IsPicked(p.Kind)).ToList(); // the workspace: the kinds picked in the overview
            foreach (var p in places)
                p.Split();
            PlacesPart("kinds, split");
            // Each call's node of this update by kind and path: the poll thread made them with the update's index (NodesByKey;
            // made here, 0.2 s with Godot's 170,000 nodes, with a numbering nothing read since the split boxes went).
            _current = Index(story).Nodes;
            PlacesPart("numbering (order, current)");
            // THREADINSIGHT_VERIFY_NUMBERS: the nodes by path made for the numbers alone (NodesByKey) are these.
            if (s_verifyNumbers)
            {
                var other = NodesByKey(story);
                int differ = other.Count == _current.Count ? _current.Count(kv => !other.TryGetValue(kv.Key, out var o) || !ReferenceEquals(o, kv.Value)) : -1;
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "threadinsight-verify-numbers.log"),
                    $"{DateTime.Now:HH:mm:ss} {_current.Count} paths: " + (differ == 0 ? "same" : $"DIFFERENT ({other.Count} by NodesByKey, {differ} other nodes)") + Environment.NewLine);
            }
            _message = places.Count == 0
                ? (Kinds.Count > 0 ? "Click a thread on the left to show it here." : "No thread stacks yet (the threads' calls are recorded from the next update on).")
                : null;
            _boxes = new List<Box>();
            double placesMs = clock.Elapsed.TotalMilliseconds;
            _builds = _folds = _keptCount = 0;
            _folded.Clear(); // the places changed: their ways too
            _wasStep = _stepNow;
            _stepNow = new HashSet<(string, string, string)>();
            // Threads that run only library code start in the same function (std::thread's _Invoke):
            // a box per kind (spdlog's queue worker and its periodic flusher were one box).
            List<Box> roots;
            {
                // One box per thread kind with its whole call tree.
                roots = new List<Box>();
                foreach (var g in places.Where(p => p.Frames.Count > 0).GroupBy(p => p.Kind).OrderBy(g => g.Key, StringComparer.Ordinal))
                {
                    var tree = BuildTreeBox(g.Key, g.ToList(), story, keep: true);
                    if (tree != null)
                        roots.Add(tree);
                }
                // Own boxes (the row menu's "own box"): from their kind's calls, picked or not (closing the kind's box took
                // them with it), and from all its places, also when none of its threads is in a recorded call now
                // (WorkerPool's threads between calls: the own box was gone in that update). Only their own ×
                // closes them.
                _ownNodes.Clear();
                for (int i = _ownBoxes.Count - 1; i >= 0; i--)
                {
                    // The thread as a whole in a box of its own since: this call's box is that box's.
                    var (kind, key, thread) = _ownBoxes[i];
                    string whole = ThreadCallTree.SplitName(kind, thread);
                    if (thread == 0 || !story.CallTrees.Any(t => t.Thread == whole))
                        continue;
                    if (_ownBoxes.Contains((whole, key, 0u)))
                        _ownBoxes.RemoveAt(i);
                    else
                        _ownBoxes[i] = (whole, key, 0);
                }
                foreach (string kind in _ownBoxes.Select(o => o.Kind).Distinct().ToList())
                {
                    var kindPlaces = _places.Values.Where(p => p.Kind == kind).ToList();
                    TraceOwn($"rebuild: kind {kind}: places {kindPlaces.Count} (with frames {kindPlaces.Count(p => p.Frames.Count > 0)}), " +
                        $"its box in the workspace {roots.Any(r => r.Kind == kind && r.OwnFrom == null)}, picked {IsPicked(kind)}");
                    foreach (var p in kindPlaces.Where(p => p.Frames.Count > 0 && !places.Contains(p)))
                        p.Split(); // as the workspace's places (only theirs are split above)
                    // All its calls, not the ones its box shows: a function or class hidden everywhere is not in the box, and with
                    // it went the own boxes of its calls and of all calls below them. As the kind's box, an own box keeps its
                    // first call whatever is hidden.
                    if (kindPlaces.Count == 0 || !Index(story).Order.TryGetValue(kind, out var calls))
                        continue;
                    foreach (var own in _ownBoxes.Where(o => o.Kind == kind).ToList())
                    {
                        var all = calls.FirstOrDefault(n => n.Key == own.Key);
                        bool made = true;
                        var node = all != null ? OwnNode(story, own, all, out made) : null;
                        if (!made)
                        {
                            // Its thread never made this call: no box, and none comes.
                            _ownBoxes.Remove(own);
                            if (_splitPending?.Key == OwnKey(own.Kind, own.Key, own.Thread))
                            {
                                _splitPending = null;
                                Mouse.OverrideCursor = null;
                            }
                            Status?.Invoke($"{LabelText(own.Thread)} has not called {ViewText.Short(all!.Function)}: no box of its own.");
                            continue;
                        }
                        if (node != null && node != all)
                            NoteOwnNodes(OwnKey(own.Kind, own.Key, own.Thread), node);
                        var ownBox = node != null ? BuildTreeBox(kind, kindPlaces, story, node, thread: own.Thread) : null;
                        TraceOwn($"rebuild:   own {own.Key}: call found {node != null}, box built {ownBox != null}");
                        if (ownBox != null)
                            roots.Add(ownBox);
                    }
                }
                if (_ownBoxes.Count > 0)
                    TraceOwn($"rebuild: boxes now {string.Join(", ", roots.Select(r => r.Key))}");
                // No kind picked, but own boxes: they are shown (the message "click a thread above" took their place; the
                // own box was built, not seen).
                if (roots.Count > 0)
                    _message = null;
            }
            double buildMs = clock.Elapsed.TotalMilliseconds - placesMs;
            // Threads of a kind outside the recorded code now (in the library between its callbacks,
            // idle in the thread pool): in the box of the kind's calls, a line of its own at the bottom
            // (the library calls the callbacks: it is below them); a box of their own if none.
            foreach (var idle in places.Where(p => p.Frames.Count == 0))
            {
                var home = roots.FirstOrDefault(r => r.Kind == idle.Kind && r.Note == null && r.OwnFrom == null); // not an own box
                if (home == null)
                {
                    roots.Add(Idle(idle));
                    continue;
                }
                home.Outside = idle.Now.ToList();
                home.Places.Add(idle);
                home.Threads.AddRange(idle.Now);
                home.Average += idle.Average;
                home.LastSeen = home.LastSeen > idle.LastSeen ? home.LastSeen : idle.LastSeen;
            }

            // Who started whom: per pair of thread kinds, from the runtime's table of thread starts.
            var kindOf = story.CallTrees.Where(t => t.Threads > 0).SelectMany(t => t.PerThread.Select(p => (p.ThreadId, t.Thread)))
                .GroupBy(x => x.ThreadId).ToDictionary(g => g.Key, g => g.First().Thread);
            // A thread that started threads before the attach and made no recorded call since (main,
            // waiting until the end): a box of its own, so its starts can be shown.
            EndedStarters(story, kindOf, kind => kind);
            foreach (uint creator in SilentStarters(story, kindOf))
            {
                // Started where threads of a known kind were started (by the same thread, in the same
                // function): of that kind (LevelDB's first fill thread, its events lost before it ended,
                // started the background thread; it was "box (T 30380): (no recorded frames)").
                if (story.ThreadStarts.TryGetValue(creator, out var own) && story.ThreadStarts
                    .Where(x => x.Key != creator && x.Value.Creator == own.Creator && x.Value.Site == own.Site && x.Value.Loading == own.Loading && kindOf.ContainsKey(x.Key))
                    .Select(x => kindOf[x.Key]).FirstOrDefault() is string sibling)
                {
                    kindOf[creator] = sibling;
                    continue;
                }
                kindOf[creator] = $"T {creator}";
                if (!IsPicked($"T {creator}"))
                    continue;
                var box = new Box
                {
                    Kind = $"T {creator}", Key = "unseen:" + creator, Unseen = true, KindThreads = 1, KindThread = creator,
                    Note = "no call seen since the attach",
                };
                _boxes.Add(box);
                roots.Add(box);
            }
            // The main thread before main: its box says so (that code itself is in "Static initialization").
            if (story.Starting.Thread is uint starting && starting != 0 && (story.Starting.Kind ?? $"T {starting}") is var startingKind)
            {
                kindOf[starting] = startingKind;
                string note = (story.Starting.Kind == null ? "main thread, " : "") + StartingNote;
                if (_boxes.FirstOrDefault(b => b.Unseen && b.Kind == startingKind) is Box there)
                    (there.Note, there.Starting) = (note, true);
                else if (IsPicked(startingKind) && !roots.Any(r => r.Kind == startingKind))
                {
                    var box = new Box { Kind = startingKind, Key = "starting:" + starting, Unseen = true, Starting = true, KindThreads = 1, KindThread = starting, Note = note };
                    _boxes.Add(box);
                    roots.Add(box);
                }
            }
            // Threads a DLL started while it loaded (DllMain, a global object's constructor): started by
            // the module loader, not by the thread that happened to load the DLL (the first caller of a
            // delay-loaded one, a LoadLibrary): a box of its own at the bottom of their module.
            if (IsPicked(LoaderKind) && story.ThreadStarts.Any(s => s.Value.Loading && kindOf.ContainsKey(s.Key)))
            {
                var box = new Box { Kind = LoaderKind, Key = "loader", Unseen = true, Note = "starts threads while a module loads" };
                _boxes.Add(box);
                roots.Add(box);
            }
            string? StarterKind(ThreadStart s) => s.Loading ? LoaderKind : kindOf.TryGetValue(s.Creator, out var k) ? k : null;
            var rootOf = roots.GroupBy(r => r.Kind).ToDictionary(g => g.Key, g => g.OrderBy(r => r.Note != null).First());
            _starts = story.ThreadStarts
                .Where(s => kindOf.ContainsKey(s.Key) && StarterKind(s.Value) is string from && kindOf[s.Key] != from)
                .GroupBy(s => (From: StarterKind(s.Value)!, To: kindOf[s.Key]))
                .Where(g => rootOf.ContainsKey(g.Key.From) && rootOf.ContainsKey(g.Key.To))
                .Select(g => new Start
                {
                    From = g.Key.From, To = g.Key.To, Count = g.Count(), FromBox = rootOf[g.Key.From], ToBox = rootOf[g.Key.To],
                    Site = string.Join(", ", g.Select(s => s.Value.Site).Where(x => x != null).Select(x => ViewText.Short(x!)).Distinct().Take(2)),
                })
                .ToList();
            // A start seen once stays while both kinds have boxes: a kind whose threads come and go (a
            // job's thread, run for a while every few seconds) has no start while none of them lives,
            // and its tree went from beside its starter to the page's left and back, each time; with
            // it every box right of the two places moved.
            foreach (var s in _starts)
                _keptStarts[(s.From, s.To)] = (s.Count, s.Site);
            foreach (var gone in _keptStarts.Keys.Where(k => !rootOf.ContainsKey(k.From) || !rootOf.ContainsKey(k.To)).ToList())
                _keptStarts.Remove(gone);
            foreach (var kv in _keptStarts.Where(kv => !_starts.Any(s => s.From == kv.Key.From && s.To == kv.Key.To)).OrderBy(kv => kv.Key.From, StringComparer.Ordinal).ThenBy(kv => kv.Key.To, StringComparer.Ordinal).ToList())
                _starts.Add(new Start { From = kv.Key.From, To = kv.Key.To, Count = kv.Value.Count, FromBox = rootOf[kv.Key.From], ToBox = rootOf[kv.Key.To], Site = kv.Value.Site });
            // A kind that starts threads of its own kind (a library's listener, a ThreadProc, starts the worker
            // ThreadProcs) has no arrow from one box to another: the row of its CreateThread says so.
            _selfStarts.Clear();
            foreach (var g in story.ThreadStarts.Where(x => kindOf.ContainsKey(x.Key) && StarterKind(x.Value) == kindOf[x.Key]).GroupBy(x => kindOf[x.Key]))
            {
                var sites = g.Select(x => x.Value.Site).Where(x => x != null).Select(x => ViewText.Short(x!)).Distinct().ToList();
                string note = $"starts{(g.Count() > 1 ? $" ×{g.Count()}" : " one")} of its own kind"; // the box's kind: short, a closed row has little room
                foreach (var b in _boxes.Where(b => b.Kind == g.Key))
                    foreach (var leaf in b.LeavesAt.SelectMany(l => l).Where(l => l.Name == "CreateThread" && l.SelfStart == null))
                        if (sites.Count == 0 || b.Frames.Concat(leaf.Chain).Any(f => sites.Contains(ViewText.Short(f.Function))))
                        {
                            leaf.SelfStart = note;
                            leaf.Label += "  · " + note;
                        }
                _selfStarts.Add((g.Key, g.Count(), string.Join(", ", sites.Take(2))));
            }

            // The roots: stuck threads first, then overdue ones, then the others by name; a kind's
            // started kinds right after it (the kind that started it the most is its starter).
            var starter = _starts.GroupBy(x => x.To).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Count).First().From);
            var started = starter.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).ToList());
            int SubtreeUrgency(string kind, HashSet<string> seen) =>
                seen.Add(kind) ? Math.Min(roots.Where(r => r.Kind == kind).Select(Urgency).DefaultIfEmpty(2).Min(),
                    started.TryGetValue(kind, out var children) ? children.Select(c => SubtreeUrgency(c, seen)).DefaultIfEmpty(2).Min() : 2) : 2;
            var ordered = new List<Box>();
            var done = new HashSet<string>();
            void Add(string kind)
            {
                if (!done.Add(kind))
                    return;
                ordered.AddRange(roots.Where(r => r.Kind == kind).OrderBy(r => r.Note != null));
                if (started.TryGetValue(kind, out var children))
                    foreach (var c in children.OrderBy(c => SubtreeUrgency(c, new HashSet<string>())).ThenBy(ViewText.Short, StringComparer.OrdinalIgnoreCase))
                        Add(c);
            }
            foreach (var kind in roots.Select(r => r.Kind).Distinct().Where(k => !starter.ContainsKey(k) || !rootOf.ContainsKey(starter[k]))
                .OrderBy(k => SubtreeUrgency(k, new HashSet<string>())).ThenBy(ViewText.Short, StringComparer.OrdinalIgnoreCase))
                Add(kind);
            foreach (var kind in roots.Select(r => r.Kind).Distinct()) // in a cycle of starts
                Add(kind);
            _roots = ordered;
            _groups = new List<Group>(); // the boxes of the picked kinds side by side, no module bands
            void Mark(Box b, Box root)
            {
                b.Root = root;
                foreach (var c in b.Children)
                    Mark(c, root);
            }
            foreach (var r in _roots)
                Mark(r, r);
            foreach (var b in _boxes.Where(b => b.Unseen))
                b.Ids = b.KindThread != 0 ? new List<(uint, bool)> { (b.KindThread, false) } : new List<(uint, bool)>();
            foreach (var b in _boxes.Where(b => !b.Unseen))
            {
                b.KindThreads = kindThreads.TryGetValue(b.Kind, out int k) ? k : 0;
                b.KindThread = kindThread.TryGetValue(b.Kind, out uint id) ? id : 0;
                // The threads seen in it lately, in a fixed order; there now or in the last seconds.
                b.Ids = b.Places.SelectMany(p => p.Seen).Where(x => b.Shows(x.Key)).GroupBy(x => x.Key)
                    .OrderBy(g => g.Key)
                    .Select(g => (g.Key, b.Threads.Any(t => t.Id == g.Key) || (now - g.Max(x => x.Value)).TotalSeconds < ActiveSeconds))
                    .ToList();
            }
            double layoutStart = clock.Elapsed.TotalMilliseconds;
            using (Perf.Time("page: Layout()"))
                Layout();
            VerifyShapes(story); // THREADINSIGHT_VERIFY_SHAPE
            VerifyKeep(story); // THREADINSIGHT_VERIFY_KEEP
            _rowMenus.Clear(); // made again when drawn: a menu of the last page had a kept box's old nodes
            _hoverRow = _menuRow = null;
            _keptBoxes = _boxes.Where(b => b.Tree && b.OwnFrom == null && b.Note == null).GroupBy(b => b.Key).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            if (_revealPending && _search.Length > 0 && _boxes.Any(b => (b.AllRows ?? b.Rows).Any(r => RowMatches(b, r.Index, r.Leaf))))
            {
                _revealPending = false; // a search made before the first boxes: its matches opened now
                Reveal();
                ShowMatch();
            }
            else if (_revealPending && _search.Length > 0 && HiddenMatchKinds().Any())
            {
                _revealPending = false; // its matches only in threads without a box: the first of them added (after this build)
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => RevealNextMatchKind()));
            }
            InvalidateMeasure();
            InvalidateVisual();
            using (Perf.Time("page: Replay()"))
            Replay(); // the boxes are new: the replay goes on (or starts: Animate all boxes before the first boxes)
            _showMs = clock.Elapsed.TotalMilliseconds;
            if (page)
                pageCost.Stop(_boxes); // before the report below (it was one page behind)
            _showParts = (Perf.On ? Perf.Report().Replace(Environment.NewLine, " | ") + " || " : "") + $"places {placesMs:N0} ms, boxes {buildMs:N0} ms ({_builds:N0} builds, {_keptCount:N0} kept, {_folds:N0} folds), layout {_showMs - layoutStart:N0} ms";
            _maxShowMs = Math.Max(_maxShowMs, _showMs);
        }

        // THREADINSIGHT_PERF: what a page built costs besides its time: the bytes it allocated (on this thread), the garbage
        // collections' pauses while it was built (of all threads: the window waits for them too), and its rows: all, and
        // those of boxes kept (KeepBox; "keep: not kept" in PageShape.cs says why the others were not).
        readonly struct PageCost
        {
            readonly long _at, _bytes;
            readonly TimeSpan _paused;
            readonly int _gen0, _gen1, _gen2;
            PageCost(long at, long bytes, TimeSpan paused)
            {
                (_at, _bytes, _paused) = (at, bytes, paused);
                (_gen0, _gen1, _gen2) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
            }
#if NET
            public static PageCost Start() => Perf.On ? new PageCost(Perf.Now, GC.GetAllocatedBytesForCurrentThread(), GC.GetTotalPauseDuration()) : default;
#else
            public static PageCost Start() => Perf.On ? new PageCost(Perf.Now, 0, TimeSpan.Zero) : default;
#endif
            public void Stop(List<Box> boxes)
            {
                if (!Perf.On)
                    return;
                Perf.AddTicks("page: built", Perf.Now - _at);
#if NET
                Perf.AddTicks("page: GC pauses", (long)((GC.GetTotalPauseDuration() - _paused).TotalSeconds * System.Diagnostics.Stopwatch.Frequency));
                Perf.Count("page: allocated (KB)", (GC.GetAllocatedBytesForCurrentThread() - _bytes) / 1024);
#endif
                Perf.Count("page: GCs gen0", GC.CollectionCount(0) - _gen0);
                Perf.Count("page: GCs gen1", GC.CollectionCount(1) - _gen1);
                Perf.Count("page: GCs gen2", GC.CollectionCount(2) - _gen2);
                foreach (var b in boxes.Where(b => b.Tree && b.OwnFrom == null))
                {
                    int rows = (b.AllRows ?? b.Rows).Count;
                    Perf.Count("page: rows", rows);
                    if (b.WasKept)
                        Perf.Count("page: rows kept", rows);
                }
            }
        }


        // The roots of a group: its trees' roots and, above them, the roots of the kinds they started.
        IEnumerable<Box> AllRoots(Group g) => g.Roots.SelectMany(Started).Concat(g.Children.SelectMany(AllRoots));

        IEnumerable<Box> Started(Box root) => new[] { root }.Concat(_startKids.TryGetValue(root, out var kids) ? kids.SelectMany(Started) : Enumerable.Empty<Box>());

        // "T 4711" and, when the program named the thread, its name: "T 4711 DbPoll".
        string LabelText(uint id) => _names.TryGetValue(id, out var name) ? $"T {id} {name}" : $"T {id}";

        // Stuck threads first (a deadlock's threads next to each other), then the rest. Not overdue ones
        // or ones in a slow call before the rest: a thread is that for a moment, again and again, and
        // each time its tree went to the front and back, and every box on the page moved.
        static int Urgency(Box root) => root.Threads.Any(t => t.Status.Stuck) ? 0 : 2;

        // Threads of a kind that are outside the recorded code now: idle in a thread pool between its
        // callbacks, or in code without hooks (their frames are not known).
        Box Idle(Place place)
        {
            var box = new Box
            {
                Places = new List<Place> { place }, Threads = place.Now.ToList(), Kind = place.Kind, Key = "idle:" + place.Kind,
                Average = place.Average, LastSeen = place.LastSeen, Note = ViewText.Short(place.Kind) + ": not in recorded code",
            };
            _boxes.Add(box);
            return box;
        }


        // The key of a tree box's row of a call: a call that makes calls has a fold marker (its keys as KeyOf makes them).
        static string TreeRowKey(Box b, CallTreeNode n) => $"{b.Key}|{n.Id}>{n.Id}:{(n.Os != OsKind.None ? n.Function : "")}";

        // The calls above the wanted rows opened (their fold markers), nothing else.
        void OpenWayTo(Box b, Func<Box, int, Leaf?, bool> wanted)
        {
            foreach (var (index, leaf) in (b.AllRows ?? b.Rows).Where(r => wanted(b, r.Index, r.Leaf)).ToList())
            {
                int id = leaf != null ? leaf.Node.Id : b.Frames[index].Id;
                for (; b.TreeParent!.TryGetValue(id, out int parentId); id = parentId)
                {
                    if (!b.TreeNodes!.TryGetValue(parentId, out var node))
                        break;
                    string key = parentId == b.Frames[0].Id ? $"{b.Key}|f{parentId}" : TreeRowKey(b, node);
                    _expanded.Add(key);
                    _openedChains.Add(key + FrameFold);
                    _openedFrames.Add(key + FrameFold);
                }
            }
        }

        // One box with the whole call tree of a thread kind: a row per call in the program's order, each a Leaf at its depth
        // below the first call (the frame); the folding, indentation and call lines come from the rows' depths as for any box.
        Box? BuildTreeBox(string kind, List<Place> kindPlaces, StoryView story, CallTreeNode? from = null, bool keep = false, uint thread = 0)
        {
            if (keep && from == null && KeepBox(kind, kindPlaces, story) is Box kept)
                return kept; // its shape the same as on the last page (PageShape.cs)
            long partAt = Perf.Now;
            void Part(string name) // the time of each part (THREADINSIGHT_PERF)
            {
                Perf.AddTicks("box: " + name, Perf.Now - partAt);
                partAt = Perf.Now;
            }
            var trees = story.CallTrees.Where(t => t.HasTree && t.Thread == kind).ToList();
            var InitExitCall = IsInitExitCall(trees);
            // A box of its own for a call (the row menu's "own box"): its calls only.
            var tops = from != null ? new List<CallTreeNode> { from } : Entries(trees, InitExitCall);
            if (tops.Count == 0)
                return null;
            _builds++;
            Part("tops");
            // Its calls and theirs (by index: Calls is a list behind an interface, a foreach boxed an enumerator per call).
            int Weight(CallTreeNode n)
            {
                int w = 1;
                var calls = n.Calls;
                for (int i = 0; i < calls.Count; i++)
                    w += Weight(calls[i]);
                return w;
            }
            var weighed = tops.Select(n => (Node: n, Weight: Weight(n))).ToList();
            int nodes = weighed.Sum(x => x.Weight); // the most rows the box gets: its lists made that big at once
            tops = weighed.OrderByDescending(x => x.Weight).ThenBy(x => x.Node.Function, StringComparer.Ordinal).Select(x => x.Node).ToList();
            var box = new Box
            {
                Places = kindPlaces, Kind = kind, Threads = kindPlaces.SelectMany(p => p.Now).ToList(), Tree = true,
                Key = from != null ? OwnKey(kind, from.Key, thread) : "tree:" + kind, OwnFrom = from?.Key, OwnThread = thread,
                Average = kindPlaces.Sum(p => p.Average), LastSeen = kindPlaces.Max(p => p.LastSeen),
                TreeNodes = new Dictionary<int, CallTreeNode>(nodes), TreeParent = new Dictionary<int, int>(nodes),
            };
            if (from != null && thread == 0)
                foreach (var o in _ownBoxes.Where(o => o.Kind == kind && o.Key == from.Key && o.Thread != 0 && _ownNodes.ContainsKey(OwnKey(kind, from.Key))))
                    (box.Taken ??= new HashSet<uint>()).Add(o.Thread);
            if (from != null)
                box.Threads.RemoveAll(t => !box.Shows(t.Id));
            Part("weights");
            var atNode = new Dictionary<int, List<ThreadNow>>();
            foreach (var t in box.Threads.Where(t => t.Frames.Count > 0))
            {
                if (!atNode.TryGetValue(t.Frames[t.Frames.Count - 1].Id, out var list))
                    atNode[t.Frames[t.Frames.Count - 1].Id] = list = new List<ThreadNow>();
                list.Add(t);
            }
            List<ThreadNow> At(CallTreeNode n) => atNode.TryGetValue(n.Id, out var l) ? l.OrderBy(t => t.Id).ToList() : new List<ThreadNow>();
            var first = tops[0];
            box.Frames.Add(first);
            box.EndingAt.Add(At(first));
            box.EndsAt.Add(box.EndingAt[0].Count > 0);
            box.LeavesAt.Add(new List<Leaf>());
            // The calls in the program's order (the call tree keeps them so), each with its depth.
            var order = new List<(CallTreeNode Node, int Depth)>(nodes);
            void Walk(CallTreeNode n, int depth)
            {
                order.Add((n, depth));
                box.TreeNodes![n.Id] = n;
                var calls = n.Calls;
                for (int i = 0; i < calls.Count; i++)
                {
                    var c = calls[i];
                    if (InitExitCall(c) || IsHiddenFunction(c))
                        continue;
                    box.TreeParent![c.Id] = n.Id;
                    Walk(c, depth + 1);
                }
            }
            Walk(first, 0);
            Part("walk");
            // Its threads: the ones in its call, also in a hidden one below it (such a thread was "not here now", its deadlock not told).
            if (from != null)
                box.Threads = box.Threads.Where(t => t.Frames.Any(f => f.Id == first.Id)).ToList();
            foreach (var other in tops.Skip(1)) // more than one entry (a start-up call and the thread's own): rows of their own, below
                Walk(other, 0);
            int seq = 0;
            var rows = new List<Leaf>(nodes);
            var merged = new HashSet<int>();
            bool IsShown(CallTreeNode n, CallTreeNode c) => box.TreeParent!.TryGetValue(c.Id, out int up) && up == n.Id;
            // Its only call shown, or null (none or several): without a list per row (200,000 rows in Godot's main thread).
            CallTreeNode? OnlyShown(CallTreeNode n)
            {
                CallTreeNode? only = null;
                var calls = n.Calls;
                for (int i = 0; i < calls.Count; i++)
                    if (IsShown(n, calls[i]))
                    {
                        if (only != null)
                            return null;
                        only = calls[i];
                    }
                return only;
            }
            var buildTime = DateTime.Now;
            // Calls of one caller whose short names are the same ("probe" for probe<1> … probe<5010>): their template
            // arguments kept, so they are told apart; other names stay short.
            var sameName = new HashSet<(int, string)>();
            {
                var seen = new HashSet<(int, string)>();
                foreach (var (n, _) in order.Skip(1))
                    if (box.TreeParent!.TryGetValue(n.Id, out int up) && !seen.Add((up, FrameName(n))))
                        sameName.Add((up, FrameName(n)));
            }
            foreach (var (n, depth) in order.Skip(1))
            {
                if (merged.Contains(n.Id))
                    continue;
                // An own function whose only call is an OS call: one row, "flush → WriteFile" (as the split boxes'
                // chains), its endpoints at it.
                var node = n;
                string label = FrameName(n);
                if (sameName.Count > 0 && box.TreeParent!.TryGetValue(n.Id, out int sameUp) && sameName.Contains((sameUp, label)))
                    label = ViewText.ShortWithArguments(n.Function) + (n.Unrecorded ? "  · not recorded" : "");
                var only = OnlyShown(n);
                if (n.Os == OsKind.None && only != null && only.Os != OsKind.None && !only.Calls.Any(c => IsShown(only, c)))
                {
                    node = only;
                    merged.Add(node.Id);
                    label += " → " + FrameName(node);
                }
                // Made in some calls of its caller only: its share ("· 75 %"), as the split boxes' rows of short ways.
                double share = double.NaN;
                CallTreeNode? caller = null;
                if (box.TreeParent!.TryGetValue(n.Id, out int parentId) && box.TreeNodes!.TryGetValue(parentId, out caller) &&
                    caller.SeqCalls >= MinCalls && n.PresentIn > 0)
                {
                    share = Math.Min(1, n.PresentIn / (double)caller.SeqCalls);
                    if (share >= StepShare)
                        share = double.NaN;
                }
                var threads = At(n);
                if (node != n)
                    threads.AddRange(At(node));
                string? shareText = double.IsNaN(share) ? null : ShareText(share); // formatted once
                rows.Add(new Leaf
                {
                    Node = node, Name = node.Os != OsKind.None ? node.Function : "", Chain = new List<CallTreeNode>(1) { n }, Head = n,
                    Label = shareText == null ? label : label + "  · " + shareText, Bare = shareText == null ? null : label,
                    Full = shareText == null ? null : label + $"\nin {shareText} of the calls of {ViewText.Short(caller!.Function)}",
                    Depth = depth, Seq = seq++, Threads = threads, Share = share, Io = IoList(node),
                    LastSeen = double.IsNaN(node.LastAgoMs) ? DateTime.MinValue : buildTime.AddMilliseconds(-node.LastAgoMs),
                });
            }
            Part("rows");
            box.Ending.AddRange(box.Threads.Where(t => t.Frames.Count > 0).OrderBy(t => t.Id));
            // The stack's order: the last call on top, the first call (the frame) at the bottom.
            box.Rows.Capacity = Math.Max(box.Rows.Capacity, box.Rows.Count + rows.Count + 1);
            for (int r = rows.Count - 1; r >= 0; r--)
                box.Rows.Add((0, rows[r]));
            box.Rows.Add((0, null));
            // Loops: a call whose calls repeat (read ×10): an arrow from the first of their rows to the last (as the split boxes').
            var rowOf = new Dictionary<int, int>(2 * box.Rows.Count);
            for (int r = 0; r < box.Rows.Count; r++)
                if (box.Rows[r].Leaf is Leaf l)
                {
                    rowOf[l.Head!.Id] = r;
                    rowOf[l.Node.Id] = r;
                }
            var loops = new List<((int, int, string, int) Loop, int Owner)>();
            foreach (var (n, depth) in order)
            {
                if (n.LoopIds.Count == 0 || n.LoopShare < MinLoopShare)
                    continue;
                var loopRows = n.LoopIds.Where(rowOf.ContainsKey).Select(id => rowOf[id]).ToList();
                if (loopRows.Count > 0)
                    loops.Add(((loopRows.Min(), loopRows.Max(), LoopLabel(n), depth), n.Id));
            }
            // The outer loops first: left (stable: the owners in the same order, for a kept box's labels).
            foreach (var (loop, owner) in loops.OrderBy(x => x.Loop.Item4))
            {
                box.Loops.Add(loop);
                box.LoopOwners.Add(owner);
            }
            Part("loops");
            MarkBuilt(box, story);
            _boxes.Add(box);
            return box;
        }


        /// <summary>
        /// The page as text with the program's names replaced: own functions F1, F2, ..., library
        /// functions L1, ... (C++ standard library names and OS calls kept). Thread ids, counts and
        /// averages, and for each place the stacks part ways, the step rule's numbers. No source
        /// files; endpoints by their kind only ("socket 1", "files 2", "console"): to send when a
        /// split looks wrong, without the program's names.
        /// </summary>
        public string DescribeAnonymized() => Describe(true);

        /// <summary>
        /// The anonymized text with every call opened (a folded row's calls are not in the text: a
        /// report saved with boxes folded missed what was asked about); the page stays as it is.
        /// </summary>
        public string DescribeAnonymizedExpanded()
        {
            bool openAll = OpenAll;
            var folded = _foldedFrames.ToList();
            string? fold = FoldFrames;
            OpenAll = true;
            FoldFrames = null;
            _foldedFrames.Clear();
            Layout();
            string text = Describe(true);
            OpenAll = openAll;
            FoldFrames = fold;
            _foldedFrames.UnionWith(folded);
            Layout();
            return text;
        }

        /// <summary>Where the boxes are (for tests: boxes must not move from one update to the next).</summary>
        public string DescribeLayout() => string.Concat(_boxes.Where(b => !b.Hidden)
            .Select(b => $"{b.Kind}{b.Key}	{b.Area.X:0}	{b.Area.Y:0}	{b.Area.Width:0}	{b.Area.Height:0}	{b.Rows.Count}\n")) + DescribeDrops();

        // For the checks: each workspace root moved over the page (every 6 px down, at each box's middle): the drop bars that
        // would be drawn inside a box, its own (still drawn where it was) too (none should be).
        string DescribeDrops()
        {
            var sb = new System.Text.StringBuilder();
            var roots = _roots.Where(r => r.Original == null && !r.Hidden && _rowOf.ContainsKey(r.Key)).ToList();
            int bars = 0, inside = 0;
            foreach (var moving in roots)
                foreach (double x in roots.Select(r => r.Area.X + r.Area.Width / 2).Distinct())
                    for (double y = 0; y < _size.Height; y += 6)
                    {
                        if (SlotAt(new Point(x, y), moving) is not Slot s)
                            continue;
                        bars++;
                        var bar = s.NewRow ? new Rect(s.Marker.X, s.Marker.Y - 2, s.Marker.Width, 4) : new Rect(s.Marker.X - 2, s.Marker.Y, 4, s.Marker.Height);
                        var over = roots.SelectMany(Subtree).FirstOrDefault(o => !o.Hidden && Rect.Intersect(o.Area, bar) is var i && !i.IsEmpty && i.Width > 0.5 && i.Height > 0.5);
                        if (over == null)
                            continue;
                        if (++inside <= 20)
                            sb.Append($"drop bar inside {over.Kind}: moving {moving.Kind} at {x:0},{y:0} new row {s.NewRow} bar {bar.X:0},{bar.Y:0},{bar.Width:0},{bar.Height:0} box {over.Area.X:0},{over.Area.Y:0},{over.Area.Width:0},{over.Area.Height:0}\n");
                    }
            sb.Append($"drop bars {bars}, inside a box {inside}\n");
            return sb.ToString();
        }

        /// <summary>The same text with the program's names (for the test apps' checks).</summary>
        public string Describe(bool anonymized)
        {
            // Anonymized: the names of this view (the same as on the boxes, and in every text saved from
            // it); else the program's names.
            var aliases = anonymized ? _aliases : new Dictionary<string, string>(StringComparer.Ordinal);
            string Make(string name, Func<string> alias) => anonymized ? alias() : name;
            string Node(CallTreeNode n)
            {
                if (n.Os != OsKind.None || n.IsLibrary && IsStandard(n.Function))
                    return n.Os != OsKind.None ? n.Function : ViewText.Short(n.Function);
                if (!aliases.TryGetValue(n.Function, out var a))
                    aliases[n.Function] = a = Make(n.Function, () => n.IsLibrary ? "L" + ++_libraryAliases : "F" + ++_ownAliases);
                return a;
            }
            string KindName(string kind)
            {
                var box = _boxes.FirstOrDefault(x => x.Kind == kind && x.Root == x && x.Frames.Count > 0);
                if (box != null)
                    return Kind(box);
                if (!aliases.TryGetValue(kind, out var a))
                    aliases[kind] = a = Make(kind, () => "F" + ++_ownAliases);
                return a;
            }
            string Kind(Box b)
            {
                var root = b.Frames.Count > 0 ? b.Frames[0] : null;
                if (root != null)
                    return Node(root);
                if (!aliases.TryGetValue(b.Kind, out var a))
                    aliases[b.Kind] = a = Make(b.Kind, () => b.Unseen && (b.Kind == LoaderKind || b.Kind.StartsWith("T ", StringComparison.Ordinal) && uint.TryParse(b.Kind.Substring(2), out _)) ? b.Kind // "T 4711": a thread id
                        : "F" + ++_ownAliases); // (the box of a program's start can have its main thread's name)
                return a;
            }
            // An endpoint: anonymized by its kind ("socket 1", "clients 2", "files 1", "pipe 1"); the
            // console is the console.
            var ends = new Dictionary<string, string>(StringComparer.Ordinal);
            string End(string name)
            {
                if (!anonymized || name == "console")
                    return name;
                if (!ends.TryGetValue(name, out var a))
                {
                    string kind = name.Split(' ')[0];
                    if (!new[] { "socket", "clients", "files", "pipe", "web", "udp", "device" }.Contains(kind))
                        kind = "handle";
                    ends[name] = a = kind + " " + (ends.Values.Count(v => v.StartsWith(kind + " ", StringComparison.Ordinal)) + 1);
                }
                return a;
            }
            var text = new System.Text.StringBuilder();
            text.AppendLine(anonymized
                ? "Thread::Insight parallel stacks, anonymized: own functions F1, F2, ..., library functions L1, ...; C++ standard library names and OS calls kept."
                : "Thread::Insight parallel stacks, with the program's names.");
            text.AppendLine("Thread::Insight build: " + ThreadInsight.Core.BuildInfo.Version);
            text.AppendLine($"events lost (rings overflowed before they were read): {_lostEvents}" +
                $" (in the first {LostStartSeconds:0} s: {_lostAtStart}; in the last {LostRecentSeconds:0} s: {_lostEvents - (_lostSamples.Count > 0 ? _lostSamples.Peek().Lost : _lostEvents)}; page shown {(DateTime.Now - _firstShow).TotalSeconds:0} s){_mutedText}");
            text.AppendLine(_behindText);
            text.AppendLine($"threads not seen (no slot was free when they started): {NotSeenThreads}");
            text.AppendLine($"calls not counted (no room in a thread's pair table): {NotCountedCalls}");
            // Threads that made no hooked call (the OS's thread pool, a DLL without hooks, blocked since
            // before the attach): on no box; by their start function and name (the program's: anonymized only how many).
            text.AppendLine($"threads without recorded calls: {QuietCount}" + (QuietThreads.Count > 0 && !anonymized ? ": " + string.Join(", ", QuietThreads) : ""));
            text.AppendLine($"calls between updates: {(ShowCalls ? "on" : "off")}; a step: made in at least {StepShare:P0} of the rounds (kept down to {StepKeep:P0}); boxes kept until closed");
            if (_startNote != null)
                text.AppendLine(_startNote);
            text.AppendLine($"viewer: last {_updateText}; this page built in {_showMs:N0} ms ({_showParts}; longest {_maxShowMs:N0} ms), drawn in {_renderMs:N0} ms (longest {_maxRenderMs:N0} ms, {_renders} times), replay frame {_replayMs:N1} ms (longest {_maxReplayMs:N0} ms, {_replays} frames); {_places.Count} places, {_boxes.Count} boxes");
            // The workspace's rows, left to right (the tests of moving boxes).
            text.AppendLine("workspace rows: " + string.Join(" | ", _roots.Where(r => r.Original == null && !r.Hidden && _rowOf.ContainsKey(r.Key))
                .GroupBy(r => _rowOf[r.Key]).OrderBy(g => g.Key).Select(g => string.Join(", ", g.OrderBy(r => r.Area.Left).Select(r => !anonymized ? r.Kind
                    : r.OwnThread != 0 ? ThreadCallTree.SplitName(Kind(r), r.OwnThread) : Kind(r))))));
            void Write(Box b, string indent)
            {
                string kindOf = b.Root == b && b.Frames.Count > 0 && b.Note == null && b.Frames[0].Function != b.Kind && !b.Unseen
                    ? (aliases.TryGetValue(b.Kind, out var ka) ? ka : aliases[b.Kind] = Make(b.Kind, () => "F" + ++_ownAliases)) : "";
                text.AppendLine($"{indent}box ({Kind(b)}){(kindOf.Length > 0 ? " of kind " + (b.OwnThread != 0 ? ThreadCallTree.SplitName(kindOf, b.OwnThread) : kindOf) : "")}: {(b.Note != null ? "(no recorded frames) " : "")}now {b.Threads.Count} · Ø {b.Average.ToString("0.0", CultureInfo.InvariantCulture)}" +
                    (b.Threads.Count > 0 ? "  threads " + string.Join(" ", b.Threads.Select(t => t.Id)) : "") +
                    (Idle(b) && !b.Unseen ? $"  (grey: no thread or call for {(ViewClock.Now - b.LastSeen).TotalSeconds:0} s)" : "") +
                    (_boxAliases.TryGetValue(b.Key, out var boxName) ? $"  [{boxName}]" : "") + // the name in its header (B1, B2, ...) with IDs shown
                    (LostText(b) is { Length: > 0 } lostHere ? $"  ({lostHere})" : "") + // in red in its header
                    (_menus.Any(m => m.Box == b) ? "  (threads menu)" : "")); // its "Threads: n" button (one thread: a label)
                if (b.Scrolls)
                    text.AppendLine($"{indent}  its rows scroll: {b.RowsView / RowHeight:0} of {b.RowsHeight / RowHeight:0} rows shown, scrolled {b.ScrollY / RowHeight:0} down");
                if (b.ScrollsX)
                    text.AppendLine($"{indent}  its rows scroll sideways: {b.ExtraX:0} px wider than shown, scrolled {b.ScrollX:0} px right");
                var allRows = b.AllRows ?? b.Rows;
                foreach (var (index, leaf) in allRows)
                {
                    var threads = leaf?.Threads ?? b.EndingAt[index];
                    var n = leaf?.Node ?? b.Frames[index];
                    string what = leaf == null ? Node(n) : leaf.More > 0 ? $"+ {leaf.More} more {(leaf.More == 1 ? "way" : "ways")}"
                        : string.Join(" → ", leaf.Chain.Select(Node).Concat(leaf.Name.Length > 0 && (leaf.Chain.Count == 0 || leaf.Chain[leaf.Chain.Count - 1] != leaf.Node) ? new[] { Node(leaf.Node) } : new string[0]));
                    // Its numbers as drawn: of the update shown (ShowNumbers: newer than the page's rows).
                    var shown = Current(b, n);
                    text.AppendLine($"{indent}  {(leaf == null ? "frame" : leaf.Block ? "step " : "row  ")} {what}  x{shown.Count}{(shown.MutedFrame ? " (muted)" : "")}" + (leaf != null ? $"  order {leaf.Order}" + (leaf.Seq > 0 ? "." + leaf.Seq : "") : "") +
                        (double.IsNaN(shown.AverageMs) ? "" : $"  avg {shown.AverageMs.ToString("0.###", CultureInfo.InvariantCulture)} ms") +
                        // A row of several frames, or of a function and its OS call: each one's calls and time (where
                        // the time goes in it; the row's count is its last call's).
                        (leaf != null && (leaf.Chain.Count > 1 || leaf.Chain.Count == 1 && leaf.Chain[0] != leaf.Node) ? "  frames: " + string.Join(" / ", leaf.Chain.Select(c => Current(b, c)).Select(f => $"x{f.Count}" +
                            (double.IsNaN(f.AverageMs) ? "" : " " + f.AverageMs.ToString("0.###", CultureInfo.InvariantCulture) + " ms"))) : "") +
                        (shown.WaitEnds != null ? $"  ({shown.WaitEnds})" : "") +
                        (threads.Count > 0 ? $"  [{threads.Count} thread(s) here now{StuckText(threads)}]" : "") +
                        (leaf != null && !double.IsNaN(leaf.Share) ? $"  in {ShareText(leaf.Share)} of the calls" : "") +
                        (leaf?.SelfStart != null ? "  " + leaf.SelfStart : "") +
                        (leaf != null && leaf.Io.Count > 0 ? "  " + string.Join(", ", leaf.Io.Select(x => (x.In ? "reads " : "writes ") + "<" + End(x.Name) + ">")) : "") +
                        // Its links to other threads (the chips), by their kinds; labels only with the program's names.
                        string.Concat(RowLinks(b, index, leaf).Select(c => $"  [{(c.Out ? "→" : "←")} {KindName(c.Thread)}{(anonymized || c.Labels.Length == 0 ? "" : " " + c.Labels)} ×{c.Count}]")) +
                        (RowHiddenByLibrary(b, index, leaf) ? "  (hidden: library)" : "") +
                        // What it calls is not recorded (deeper than the recording depth): "record deeper" at it on the page.
                        (CutOff(b, index, leaf) ? "  (cut off: deeper than the recording depth)" : "") +
                        (n.CallsNotRecorded ? "  (its calls not recorded: the recording depth was lower then; below them from the pair table)" : "") +
                        (n.Unrecorded ? "  (not recorded: from the pair table, no order or time)" : "") +
                        // Which functions are global objects' constructors and destructors (the anonymized names do not tell).
                        ((leaf == null ? new[] { n } : leaf.Chain.Concat(new[] { leaf.Node })).Any(f => IsStaticInit(f.Function)) ? "  (start-up code: global object)" : "") +
                        (shown.CallsBelow > 0 ? $"  below: {shown.CallsBelow} calls{(shown.BelowAgoMs < ActiveSeconds * 1000 ? ", active" : "")}" : ""));
                }
                // As if all were open (the rows of all).
                foreach (var name in b.Io.Select(x => x.Name))
                    text.AppendLine($"{indent}  endpoint box <{End(name)}>: " + string.Join(", ", allRows.Select((r, i) => (r.Leaf, i))
                        .SelectMany(x => (x.Leaf?.Io ?? Array.Empty<(string, bool)>()).Where(io => io.Item1 == name).Select(io => $"{(io.Item2 ? "into" : "from")} row {x.i + 1}"))));
                foreach (var (first, last, label, _) in b.AllLoops ?? b.Loops)
                    text.AppendLine($"{indent}  loop arrow {label}: rows {first + 1}..{last + 1} from the top");
                // The call lines: who makes which calls one after another (first the lowest).
                string RowName(int r) => allRows[r].Leaf is Leaf l ? (l.Chain.Count > 0 ? string.Join(" → ", l.Chain.Select(Node)) : Node(l.Node)) : Node(b.Frames[allRows[r].Index]);
                foreach (var (caller, calls, _) in b.AllRows != null ? b.AllLines : b.Lines)
                    text.AppendLine($"{indent}  calls of {RowName(caller)} (row {caller + 1}): {string.Join(", ", calls.Select(c => RowName(c) + $" (row {c + 1})"))}");
                if (b.Outside != null)
                    text.AppendLine($"{indent}  outside: {OutsideOf(b.Outside)}" + (b.Outside.Count > 0 ? $"  [{b.Outside.Count} thread(s) here now]" : ""));
                foreach (var d in b.Decisions)
                {
                    bool byCalls = d.WholeCalls >= MinCalls;
                    bool again = b.Decisions.IndexOf(d) > 0 && b.Decisions[b.Decisions.IndexOf(d) - 1].Parent == d.Parent;
                    text.AppendLine($"{indent}  {(again ? "then, the steps folded, " : "")}ways after {Node(d.Parent)} (x{d.Parent.Count}): " + (d.Once
                        ? "its one call, returned: all steps"
                        : byCalls
                        ? $"told by its {d.WholeCalls} whole calls"
                        : d.Parent.RoundIds.Count > 0 && !d.NoRound ? "its round: the calls it repeats"
                        : $"rounds {d.Rounds} from " + (d.RoundsFrom == null ? "its own count" : Node(d.RoundsFrom) + $" x{d.RoundsFrom.Count}")));
                    // Over 100 % for a call made more often than the rounds (twice a round: 200 %).
                    static string Percent(double share) => share > 0 && share < 0.01 ? "< 1 %" : (share * 100).ToString("0", CultureInfo.InvariantCulture) + " %";
                    foreach (var w in d.Ways)
                        text.AppendLine($"{indent}    {Node(w.Head)}  x{w.Count}  (" + (byCalls
                            ? $"in {Percent(w.Present / (double)d.WholeCalls)} of its calls"
                            : d.Rounds > 0 ? Percent(w.Count / (double)d.Rounds) : "?") +
                            $"), {w.Fold}: {(w.Step ? "step, folded" : d.AsRows.Contains(w.Head) ? "a row with its share" : "split")}");
                    if (d.Parent.LoopIds.Count > 0 && !again) // the frame's loop, said once
                    {
                        var looping = d.Ways.Where(w => d.Parent.LoopIds.Contains(w.Head.Id)).Select(w => Node(w.Head)).ToList();
                        text.AppendLine($"{indent}    loop: {(looping.Count > 0 ? string.Join(", ", looping) : "(calls not among these ways: short ones, no place)")} ×{d.Parent.LoopMin}–{d.Parent.LoopMax} in {d.Parent.LoopShare:P0} of its calls");
                    }
                }
                foreach (var c in b.Children)
                    Write(c, indent + "    ");
            }
            // As the page draws them: per module band (M1.exe, M2.dll: the names left out), its
            // starters at the bottom (a copy: a starter from another module), its trees; then who
            // started whom.
            var modules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string Module(string title)
            {
                if (!modules.TryGetValue(title, out var m))
                    modules[title] = m = Make(title, () => "M" + (modules.Count + 1) + // (the end of "Acme.Orders" is its name's)
                        new[] { ".exe", ".dll" }.FirstOrDefault(e => title.EndsWith(e, StringComparison.OrdinalIgnoreCase)));
                return m;
            }
            string Function(string name)
            {
                if (!aliases.TryGetValue(name, out var a))
                    aliases[name] = a = Make(name, () => "F" + ++_ownAliases);
                return a;
            }
            var written = new HashSet<Box>();
            foreach (var band in _groups)
            {
                text.AppendLine($"module {Module(band.Title)}" + (_collapsed.Contains(band.Key) ? " (closed)" : ""));
                foreach (var b in band.Base)
                    if (b.Key.StartsWith("copy:", StringComparison.Ordinal))
                        text.AppendLine($"  starter from another module (a copy): box ({Kind(b)})");
                    else if (written.Add(b))
                        Write(b, "  ");
                foreach (var r in AllRoots(band))
                    if (written.Add(r))
                        Write(r, "  ");
            }
            // The workspace (no module bands on the page): the boxes by their thread kind's module, as the split page's bands.
            // The file names ("dbclient.dll") by module name ("dbclient"), as the bands say them.
            var files = (_pageStory?.ModuleOrder ?? Enumerable.Empty<string>()).GroupBy(f => System.IO.Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => System.IO.Path.GetFileName(g.First()), StringComparer.OrdinalIgnoreCase);
            string FileOf(string module) => files.TryGetValue(module, out var file) ? file : module;
            foreach (var g in _roots.Where(r => !written.Contains(r) && r.Original == null)
                    .GroupBy(r => FileOf(Kinds.FirstOrDefault(k => k.Kind == r.Kind)?.Module is string m && m.Length > 0 ? m
                        : r.Frames.Count > 0 && r.Frames[0].Module.Length > 0 ? r.Frames[0].Module : "(module not known)"))
                    .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                {
                    text.AppendLine($"module {Module(g.Key)}");
                    foreach (var r in g)
                        if (written.Add(r))
                            Write(r, "  ");
                }
            foreach (var r in _roots.Where(r => !written.Contains(r)))
                Write(r, "");
            InitExit.Describe(text, _initExit, Node, m => Module(anonymized ? FileOf(m) : m)); // one M1 for "app" and "app.exe"
            foreach (var start in _starts.Where(x => x.FromBox != null && x.ToBox != null))
                text.AppendLine($"start: {Kind(start.FromBox!)} started {Kind(start.ToBox!)} x{start.Count}" + (start.Site.Length > 0 ? " in " + Function(start.Site) : ""));
            foreach (var (kind, count, site) in _selfStarts)
                text.AppendLine($"start: {Function(kind)} started its own kind x{count}" + (site.Length > 0 ? " in " + Function(site) : ""));
            // Where events were lost, and what wrote the most of them (what fills the rings).
            if (_lostByKind.Count > 0)
                text.AppendLine("events lost by thread kind: " + string.Join(", ", _lostByKind.OrderByDescending(kv => kv.Value).Select(kv => $"{(kv.Key.StartsWith("(", StringComparison.Ordinal) ? kv.Key : Function(kv.Key))} {kv.Value}")));
            if (_topEvents.Count > 0)
                text.AppendLine("most events recorded (function: events read): " + string.Join(", ", _topEvents.Select(t =>
                    $"{(t.Os || t.Library && IsStandard(t.Function) ? (t.Os ? t.Function : ViewText.Short(t.Function)) : aliases.TryGetValue(t.Function, out var a) ? a : aliases[t.Function] = Make(t.Function, () => t.Library ? "L" + ++_libraryAliases : "F" + ++_ownAliases))} {t.Events}")));
            return text.ToString();
        }

        // A function of the C++ standard library (its name says nothing about the program): kept in the
        // anonymized text. Only names of the standard's own namespace and the compiler's helpers.
        static bool IsStandard(string function)
        {
            string f = function;
            if (f.StartsWith("std::", StringComparison.Ordinal) || f.StartsWith("_", StringComparison.Ordinal))
                return true;
            string head = ViewText.Short(f);
            return new[]
            {
                "sleep_for", "sleep_until", "invoke", "construct_at", "destroy_at", "condition_variable::", "mutex::", "recursive_mutex::",
                "unique_lock::", "lock_guard::", "scoped_lock::", "thread::", "uniform_int_distribution::", "uniform_real_distribution::",
                "mersenne_twister_engine::", "basic_string::", "vector::", "deque::", "list::", "map::", "unordered_map::", "allocator::",
                "function::", "shared_ptr::", "unique_ptr::", "atomic::", "duration::", "time_point::", "future::", "promise::",
            }.Any(k => head.StartsWith(k, StringComparison.Ordinal) && (k.EndsWith("::", StringComparison.Ordinal) ? true : head == k));
        }

        static int IndexOf(IReadOnlyList<int> ids, int id)
        {
            for (int i = 0; i < ids.Count; i++)
                if (ids[i] == id)
                    return i;
            return -1;
        }

        // A way as rows of its caller, null when it has alternatives below it: straight to its OS
        // calls, one row per OS call ("JobQueue::push → WaitForSingleObject"); with steps of its own, its
        // rows as a box of it would have them (its frames with their rows above them), kept together.
        // Once per way and depth in a page's build: a way's rows needed its box built, whose ways needed
        // theirs, and each level asked again (before and after folding its steps): the work doubled
        // with every level of ways in ways. Handlers that decode data (four levels of four ways) made
        // 28,000 builds for 115 places, and the page did not finish in a real program.
        readonly Dictionary<string, List<Leaf>?> _folded = new Dictionary<string, List<Leaf>?>(StringComparer.Ordinal);

        // The anonymized names (F1 own, L1 library) for this view's life: on its boxes and in each text
        // saved from it, so a box on the screen is the one the text names ("box (L7)").
        readonly Dictionary<string, string> _aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        int _ownAliases, _libraryAliases;

        // A box's name in its header: B1, B2, ... in the order the boxes came, the same for a box as long as it is there
        // (it was its first function's, F1, which made "box F1" and "function F1" the same name).
        readonly Dictionary<string, string> _boxAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        int _boxAliasCount;
        string Alias(Box b)
        {
            if (!_boxAliases.TryGetValue(b.Key, out var a))
                _boxAliases[b.Key] = a = "B" + ++_boxAliasCount;
            return a;
        }

        // A function's anonymized name, given when first asked for ("" for an OS call or the C++
        // standard library: the texts name those as they are).
        string AliasOf(CallTreeNode n)
        {
            if (n.Os != OsKind.None || n.IsLibrary && IsStandard(n.Function))
                return "";
            if (!_aliases.TryGetValue(n.Function, out var a))
                _aliases[n.Function] = a = n.IsLibrary ? "L" + ++_libraryAliases : "F" + ++_ownAliases;
            return a;
        }

        bool _showAliases;
        /// <summary>
        /// Each row begins with the anonymized names of its functions ("F17: ", "F17→F18: "), the
        /// ones a saved anonymized text has: to talk about a row without the program's names.
        /// </summary>
        public bool ShowAliases
        {
            get => _showAliases;
            set
            {
                _showAliases = value;
                Layout();
                InvalidateMeasure();
                InvalidateVisual();
            }
        }

        // A leaf's label's width (RowLabel's text), by its label and its functions' anonymized names: a box built anew has new
        // leaves (their widths not kept; its nodes are new objects too), most with the labels of the last page's. Its text made
        // only when not measured yet.
        double LeafLabelWidth(Leaf leaf, double dpi)
        {
            if (_labelWidthsDpi != dpi || _labelWidths.Count > 500_000)
            {
                _labelWidths.Clear();
                _labelWidthsDpi = dpi;
            }
            string names = "";
            if (_showAliases && leaf.More == 0)
                names = leaf.Chain.Count == 0 ? AliasOf(leaf.Node) : leaf.Chain.Count == 1 ? AliasOf(leaf.Chain[0])
                    : string.Join("→", leaf.Chain.Select(AliasOf).Where(a => a.Length > 0));
            // A share ("  · 75 %") measured apart: its number changes from page to page, the name before it not (each label
            // with a share was a text not measured yet: 680 of them at each build of a MariaDB box, nearly all of the time).
            // The two widths added up: spaces between them, no kerning across.
            string bare = leaf.Bare ?? leaf.Label;
            var key = (bare, names);
            if (!_labelWidths.TryGetValue(key, out double width))
                _labelWidths[key] = width = TextWidth(names.Length > 0 ? names + ": " + bare : bare, NameBoldFont, NameSize, dpi);
            if (leaf.Bare != null)
                width += TextWidth(leaf.Label.Substring(leaf.Bare.Length), NameBoldFont, NameSize, dpi);
            return width;
        }
        readonly Dictionary<(string Label, string Names), double> _labelWidths = new Dictionary<(string, string), double>();
        double _labelWidthsDpi;

        // What a row says: its label, after its functions' anonymized names when they are shown.
        string RowLabel(Box b, int index, Leaf? leaf)
        {
            string label = leaf?.Label ?? FrameName(b.Frames[index]);
            string names = RowAliases(b, index, leaf);
            return names.Length > 0 ? names + ": " + label : label;
        }

        // The anonymized names before a row's label ("F4"), "" when not shown.
        string RowAliases(Box b, int index, Leaf? leaf)
        {
            if (!_showAliases || leaf != null && leaf.More > 0)
                return "";
            var nodes = leaf == null ? new List<CallTreeNode> { b.Frames[index] } : leaf.Chain.Count > 0 ? leaf.Chain : new List<CallTreeNode> { leaf.Node };
            return string.Join("→", nodes.Select(AliasOf).Where(a => a.Length > 0));
        }

        // Its widest shown row: its label (kept per leaf), the columns, its indentation, "+N", its chips.
        double RowsWidthOf(Box b, double columns, double dpi)
        {
            double rowsWidth = 0;
            for (int row = 0; row < b.Rows.Count; row++)
            {
                var (index, leaf) = b.Rows[row];
                rowsWidth = Math.Max(rowsWidth, LabelWidth(b, index, leaf, dpi) + 12 + columns +
                    b.ToggleRoom + b.Nest[row] * OpenIndent + (b.MoreCount[row] > 0 ? TextWidth(MoreText(b, row), Font, 11, dpi) : 0) +
                    RowChipsWidth(b, row, dpi));
            }
            return rowsWidth;
        }

        // A row's label's width, kept with its leaf while its label is the same string (a kept box's rows: only the changed
        // ones measured again).
        double LabelWidth(Box b, int index, Leaf? leaf, double dpi)
        {
            if (leaf == null)
                return TextWidth(RowLabel(b, index, leaf), NameBoldFont, NameSize, dpi);
            if (!ReferenceEquals(leaf.WidthOf, leaf.Label) || leaf.WidthAliases != _showAliases || leaf.WidthDpi != dpi)
            {
                leaf.Width = LeafLabelWidth(leaf, dpi);
                leaf.WidthOf = leaf.Label;
                leaf.WidthAliases = _showAliases;
                leaf.WidthDpi = dpi;
            }
            return leaf.Width;
        }

        // Sizes, then the roots left to right in rows as wide as the page (each tree's root at the
        // bottom of its row, what its threads go on to above it).
        // sizesOnly: the boxes' rows as they are, only their sizes and places anew (a box resized with the mouse, the window
        // resized): no Collapse and no row widths. Godot's page with all rows open: 1.9 s a layout, those two nearly all of
        // it; after a resize the next scroll waited for it.
        void Layout(bool sizesOnly = false)
        {
            _replayVersion++; // the replay's visits and excerpts anew (rows moved or changed)
            var folds = (_expanded.Count, _collapsed.Count, _openedChains.Count, _openedFrames.Count, _openAll, _foldVersion);
            if (folds != _foldsKept)
            {
                _heightKept.Clear();
                _foldsKept = folds;
            }
            double dpi = Dpi();
            double number = Text(CountText(9_999_999), Font, 11, TextBrush, dpi).Width;
            _countRoom = Math.Max(number, Text("self calls", Font, 10.5, TextBrush, dpi).Width);
            _sumRoom = Math.Max(number, Text(SumCaption, Font, 10.5, TextBrush, dpi).Width);
            double? boxLimit = BoxLimit();
            _rightRoom = Math.Max(Math.Max(WaitRoom(true, dpi), Text("self last call", Font, 10.5, TextBrush, dpi).Width), new[] { 999.0, 59_000, 3_000_000, 30_000_000 }.Max(ms => Text(ViewText.Elapsed(ms) + " ago", Font, 11, TextBrush, dpi).Width));
            foreach (var b in _boxes)
            {
                double width = Math.Max(Text("now 99 · Ø 99,9", BoldFont, 11.5, TextBrush, dpi).Width, Text("T 99999 · Ø 9,9", BoldFont, 11.5, TextBrush, dpi).Width) + 16;
                // Its anonymized name right in the header (with the functions' ones), the title centered: room for it and the ×
                // on both sides. The name given also while not shown: the same one when it is.
                string alias = Alias(b);
                b.Alias = _showAliases ? alias : "";
                double headRight = (b.Alias.Length > 0 ? Text(b.Alias, Font, 10.5, DimTextBrush, dpi).Width : 0) + 6 + 20;
                width = Math.Max(width, Text("now 99 · Ø 99,9", BoldFont, 11.5, TextBrush, dpi).Width + 2 * (headRight + TextPad));
                if (b.Tree)
                    width = Math.Max(width, Text(Header(b), BoldFont, 11.5, TextBrush, dpi).Width + 16 + 2 * headRight);
                double head = width; // the header alone: no reason for a scroll bar under the rows (its title is trimmed)
                width = 0;
                // Every row: its name, then its call count and how long ago (or the wait), in columns
                // as wide as they can get: the box keeps its width (+ 6: no cut by rounding).
                double columns = CountColumns + 6;
                if (b.Ending.Count > 0 || b.Outside is { Count: > 0 })
                    _lastEnding[b.Key] = DateTime.Now;
                // A kept box (KeepBox): its rows folded as they were (the view's state is the same since its last Collapse: a
                // change of it lays the page out at once), its threads and loop labels anew; its widths again when its texts
                // changed. Once: the next layout (a click) collapses it again.
                bool keptBox = b.Kept && b.AllRows != null && !double.IsNaN(b.RowsWidth) && b.FoldVersion == _foldVersion && b.MeasuredDpi == dpi;
                b.Kept = false;
                bool measured = (sizesOnly || keptBox && !b.TextsChanged) && !double.IsNaN(b.RowsWidth) && b.MeasuredDpi == dpi;
                if (keptBox)
                    using (Perf.Time("layout: kept box"))
                        InsideAndLoops(b);
                else if (!measured)
                    using (Perf.Time("layout: Collapse"))
                        Collapse(b);
                b.NowLines.Clear();
                if (b.CardBelow > 0)
                    b.NowLines.AddRange(NowLines(b));
                b.PathStub = false;
                if (b.Original != null || b.PathStub)
                {
                    var original = b.Original;
                    // A copy of a starter at another module's band (its start lines go up from it): one line, its name,
                    // a click to the box itself; its rows only there (MariaDB's main was twice on the page, all of it).
                    // A box threads only pass through: one line too, "⋯ name", a click shows it whole.
                    b.Rows.Clear();
                    b.Toggle = Array.Empty<int>();
                    b.ToggleKey = Array.Empty<string>();
                    b.HiddenIn = b.MoreCount = b.OpenAdds = b.Nest = b.LinksIn = Array.Empty<int>();
                    b.Inside = Array.Empty<List<ThreadNow>>();
                    b.Loops.Clear();
                    b.Kids.Clear();
                    b.Io.Clear();
                    b.Note = null;
                    b.Outside = null;
                    b.ToggleRoom = 0;
                    b.Indent = b.Gutter = 0;
                    b.IdLines = 0;
                    b.Chip = false;
                    b.CopyTitle = original != null
                        ? $"{ViewText.Short(b.Kind)} · copy of {(original.Alias.Length > 0 ? original.Alias : "the box")} in {b.OriginalModule} ↗"
                        : $"⋯ {(b.Frames.Count > 0 ? FrameName(b.Frames[0]) : ViewText.Short(b.Kind))}{(b.Threads.Count > 0 ? $" · {b.Threads.Count} through" : "")}";
                    b.Width = Math.Ceiling(Math.Max(MinBoxWidth, Text(b.CopyTitle, BoldFont, 11.5, TextBrush, dpi).Width + 2 * TextPad + 70) / 20) * 20;
                    b.Height = HeaderHeight + 2;
                    continue;
                }
                if (measured)
                    width = Math.Max(width, b.RowsWidth);
                else
                {
                    double rowsWidth;
                    using (Perf.Time("layout: row widths"))
                        rowsWidth = RowsWidthOf(b, columns, dpi);
                    b.RowsWidth = rowsWidth;
                    b.MeasuredDpi = dpi;
                    width = Math.Max(width, rowsWidth);
                }
                if (b.Note != null)
                    width = Math.Max(width, Text(b.Note, Font, 11.5, TextBrush, dpi).Width);
                foreach (var nowLine in b.NowLines)
                    width = Math.Max(width, Text(nowLine.Text, Font, 11.5, TextBrush, dpi).Width + 24 + Text(nowLine.Right, Font, 11, DimTextBrush, dpi).Width);
                // The "between calls" line: as wide as it is drawn (no count column right of it). With the columns, the box
                // grew 20 px whenever some of its threads were between calls and shrank again, every few seconds.
                if (b.Outside != null)
                    width = Math.Max(width, Text(OutsideText, Font, 11.5, TextBrush, dpi).Width + 12);
                // The loop arrows left of the rows: their repetitions ("×3–78"), then the arrows side by side.
                // Columns for the loop arrows: a loop goes into the first column with no loop on its rows (outer ones
                // first, as sorted); loops on rows apart share a column. One column each: opened, a box with loops on
                // many rows had its rows pushed far right, past the box's middle.
                // A box that will scroll (taller than the limit; as its height below): its loop arrows in at most
                // ScrollLoopColumns columns (loops on many rows had a strip of a column each, its rows far right),
                // and two thirds of the width it needs (its names cut where they are longer).
                bool tall = boxLimit is double tallLimit && HeaderHeight + IdsHeight + 2 + 6 + b.NowLines.Count * RowHeight + (HasChips(b) ? IdsHeight : 0) +
                    Math.Max(1, b.Rows.Count + (b.Outside != null ? 1 : 0)) * RowHeight > tallLimit;
                bool loopsKept = measured && b.ShortLoops == tall && b.LoopColumn.Length == b.Loops.Count; // a resize: as they were
                b.ShortLoops = tall;
                if (!loopsKept)
                {
                b.LoopColumn = new int[b.Loops.Count];
                var columnWidth = new List<double>();
                var columnLoops = new List<List<(int First, int Last)>>();
                for (int l = 0; l < b.Loops.Count; l++)
                {
                    var (first, last, label, _) = b.Loops[l];
                    int column = 0;
                    while (column < columnLoops.Count && columnLoops[column].Any(o => o.First <= last && first <= o.Last))
                        column++;
                    if (tall)
                        column = Math.Min(column, ScrollLoopColumns - 1); // the last column shared (nested ones drawn smaller in it)
                    if (column == columnLoops.Count)
                    {
                        columnLoops.Add(new List<(int, int)>());
                        columnWidth.Add(0);
                    }
                    columnLoops[column].Add((first, last));
                    columnWidth[column] = Math.Max(columnWidth[column], Text(tall ? ShortLoopLabel(label) : label, Font, 9.5, LoopBrush, dpi).Width + 3 + 5);
                    b.LoopColumn[l] = column;
                }
                b.ColumnAt = new double[columnWidth.Count];
                for (int c = 1; c < columnWidth.Count; c++)
                    b.ColumnAt[c] = b.ColumnAt[c - 1] + columnWidth[c - 1];
                b.LoopLabels = columnWidth.Sum();
                b.Indent = b.Loops.Count == 0 ? 0 : 4 + b.LoopLabels + 6;
                }
                // In steps of 20: a row's text getting a little wider or narrower (its share, "· 9 %" then
                // "· 10 %"; a thread's label) changed the box's width, and every box right of it moved.
                // The widest a box gets, plus its deepest indentation: the rows of calls nested ten deep
                // were cut off at the box's right edge (their counts and names).
                // And its links' chips (the name is not cut for them).
                if (!measured)
                {
                    b.NestRoom = b.ToggleRoom + (b.Nest.Length > 0 ? b.Nest.Max() : 0) * OpenIndent;
                    b.ChipRoom = b.Rows.Count == 0 ? 0 : Enumerable.Range(0, b.Rows.Count).Max(r => RowChipsWidth(b, r, dpi));
                }
                double nestRoom = b.NestRoom, chipRoom = b.ChipRoom;
                double inside = width + 2 * TextPad + b.Indent + b.Gutter;
                width = Math.Max(head, width);
                b.Width = Math.Min(MaxBoxWidth + b.Indent + b.Gutter + nestRoom + chipRoom, Math.Ceiling(Math.Max(MinBoxWidth, width + 2 * TextPad + b.Indent + b.Gutter) / 20) * 20);
                if (tall)
                    b.Width = Math.Max(MinBoxWidth, Math.Ceiling(b.Width * 2 / 3 / 20) * 20);
                _boxSize.TryGetValue(b.Key, out var bySize);
                // The workspace's boxes all of one size to start with: their rows scroll in it (sideways
                // too), a box no longer grows when calls are opened in it. Resized with the mouse: that size.
                bool startSize = b.Tree && b.Original == null && !b.PathStub && !b.Key.StartsWith("copy:", StringComparison.Ordinal);
                bool startWidth = startSize && bySize.Width == null;
                double boxWidth = FitWidth ? FittedWidth() : StartWidth;
                if (startWidth)
                    b.Width = boxWidth - BarRoom; // the room of its scroll bar added below: as wide with a bar as without
                if (bySize.Width is double byWidth)
                    b.Width = Math.Max(MinBoxWidth, FitWidth && _scroller != null ? Math.Min(byWidth, FitRoom() - BarRoom) : byWidth); // resized with the mouse
                // Narrower than its rows need (the widest box allowed, a scrolling box's two thirds): scrolled sideways, no
                // name cut. A few pixels: not worth a bar.
                double needed = Math.Ceiling(inside);
                b.ExtraX = b.Rows.Count > 0 && needed - b.Width > 8 ? needed - b.Width : 0;
                b.ScrollX = b.ScrollsX && _boxScrollX.TryGetValue(b.Key, out double keptX) ? Math.Max(0, Math.Min(keptX, b.ExtraX)) : 0;
                if (s_traceWidth)
                    TraceWidth(b, width, columns, dpi);
                // Its endpoints, in the order of their first row (a resize, a kept box: as they were). Not at a starter's copy at a band's
                // bottom: its own box has them.
                if (!measured && !keptBox)
                {
                b.Io.Clear();
                using (Perf.Time("layout: endpoints"))
                for (int row = 0; row < b.AllRows!.Count && !b.Key.StartsWith("copy:", StringComparison.Ordinal); row++)
                    foreach (var (name, input) in b.AllRows[row].Leaf?.Io ?? Array.Empty<(string, bool)>())
                    {
                        var end = b.Io.FirstOrDefault(x => x.Name == name);
                        if (end == null)
                            b.Io.Add(end = new IoEnd { Name = name });
                        if (!end.Rows.Contains((b.SlotOf[row], input))) // a hidden row's: at the row it is hidden in
                            end.Rows.Add((b.SlotOf[row], input));
                    }
                // In the order of their rows.
                b.Io.Sort((x, y) =>
                {
                    int c = x.Rows.Average(r => r.Row).CompareTo(y.Rows.Average(r => r.Row));
                    return c != 0 ? c : x.Rows.Min(r => r.Row).CompareTo(y.Rows.Min(r => r.Row));
                });
                }
                // Its threads: one line, also when no thread is there (the box keeps its height while short-lived threads come
                // and go); one button for them ("Threads: 2 ▾"), not a label each.
                b.IdLines = 1;
                b.Chip = b.Ids.Count > 0;
                double rowsHeight = Math.Max(1, b.Rows.Count + (b.Outside != null ? 1 : 0)) * RowHeight;
                double others = HeaderHeight + b.IdLines * IdsHeight + (b.IdLines > 0 ? 2 : 0) + 6 +
                    b.NowLines.Count * RowHeight + (HasChips(b) ? IdsHeight : 0) + // a card's lines; the chips (its tree, its idle boxes)
                    (b.ScrollsX ? HBarRoom : 0); // its bar to scroll sideways
                // Taller than the window: as high as it, its rows scrolled inside (kept where they were scrolled to).
                b.RowsHeight = rowsHeight;
                b.RowsView = boxLimit is double limit && others + rowsHeight > limit
                    ? Math.Max(5 * RowHeight, Math.Floor((limit - others) / RowHeight) * RowHeight) : double.PositiveInfinity;
                double startRows = Math.Min(b.RowsView, Math.Max(3 * RowHeight, Math.Floor((StartHeight - others) / RowHeight) * RowHeight));
                if (startSize && bySize.Rows == null)
                    b.RowsView = rowsHeight > startRows ? startRows : double.PositiveInfinity; // all its rows fit: no bar
                if (bySize.Rows is double byRows) // resized with the mouse: its rows in that height (all of them fit: not scrolled)
                    b.RowsView = byRows >= rowsHeight ? double.PositiveInfinity : Math.Max(3 * RowHeight, Math.Floor(byRows / RowHeight) * RowHeight);
                b.ScrollY = b.Scrolls && _boxScroll.TryGetValue(b.Key, out double kept) ? Math.Max(0, Math.Min(kept, rowsHeight - b.RowsView)) : 0;
                // As high as its rows (up to the start size; a folded box had a large empty
                // area). Not lower while the page updates (rows come and go with the threads: the boxes below jumped): the
                // highest it was, until the user opens or folds calls (ExpandedChanged).
                if (startSize && bySize.Rows == null)
                {
                    double fit = Math.Min(rowsHeight, startRows);
                    if (_heightKept.TryGetValue(b.Key, out double was) && was > fit)
                        fit = Math.Min(was, startRows);
                    _heightKept[b.Key] = fit;
                    b.RowsRoom = fit;
                }
                else
                    b.RowsRoom = 0;
                b.Height = others + RowsShown(b);
                if (b.Scrolls || startWidth)
                    b.Width += BarRoom; // its scroll bar beside its rows
            }
            using (Perf.Time("layout: measure"))
            foreach (var r in _roots.Concat(_groups.SelectMany(g => g.Base)).Distinct()) // the copies at a band's bottom too
                Measure(r);
            double wrap = FitWidth && _scroller != null ? FitRoom() + 1 : Math.Max(800, ((Parent as ScrollViewer)?.ViewportWidth ?? 0) - 2 * Pad);
            double top = Pad, right = Pad + 400;
            void Hide(Box b, bool hidden)
            {
                b.Hidden = hidden;
                foreach (var c in b.Children)
                    Hide(c, hidden);
                if (_startKids.TryGetValue(b, out var kids))
                    foreach (var k in kids)
                        Hide(k, hidden);
            }
            {
                // The workspace: the picked kinds' boxes left to right in the order they were picked, wrapping at the page's
                // width. No module bands, no start lines. A line of links on top: the calls before and after main per module.
                double y = Pad + (_initExitCount.Count > 0 && ShowInitStrip ? InitStripHeight : 0), x = Pad, rowHeight = 0, widest = FitWidth ? Pad + 100 : Pad + 400;
                // A box stays in the row it was put in (a box whose calls were opened got wider, no longer
                // fitted its row and went down to the next one, and the boxes after it with it): the boxes after it in its row
                // move right, past the page's width if need be. New boxes go where there is room; all of them again when the
                // window's width changed. Fitted to the window, the boxes keep their width: simply as many in a row as fit
                // (kept rows grew past the page's width as kinds came between them).
                if (Math.Abs(wrap - _rowsWrap) > 1)
                {
                    _rowOf.Clear();
                    _dropped.Clear();
                    _rowsWrap = wrap;
                }
                // rowWas: the number this row's boxes had before. Not rowAt: a row emptied (its box moved or closed) is gone, the
                // rows below it go up (a box dropped beside the one of the next row went below it).
                int rowAt = 0, rowWas = 0;
                bool rowEmpty = true;
                var placed = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in _roots.Where(r => r.Original == null).OrderBy(r => Seq(r.Kind)))
                {
                    Hide(r, false);
                    double w = r.SubtreeWidth, h = r.SubtreeHeight;
                    // Its row as before (as laid out, or where it was dropped). Fitted to the window: only once boxes were moved, they
                    // keep them (one dropped at the start of the next row went back: its order was the same), and a
                    // full row still goes on in the next.
                    bool had = _rowOf.TryGetValue(r.Key, out int keptRow), kept = had && (!FitWidth || _dropped.Contains(r.Key)), byRow = kept && !FitWidth;
                    if (!rowEmpty && (byRow ? keptRow > rowWas : x + w > Pad + wrap || kept && keptRow > rowWas))
                    {
                        x = Pad;
                        y += rowHeight + BoxGap; // as between boxes side by side
                        rowHeight = 0;
                        rowAt++;
                        rowWas++;
                        rowEmpty = true;
                    }
                    if (rowEmpty && had)
                        rowWas = keptRow;
                    _rowOf[r.Key] = rowAt;
                    placed.Add(r.Key);
                    Position(r, x, y + h);
                    rowEmpty = false;
                    x += w + BoxGap;
                    rowHeight = Math.Max(rowHeight, h);
                    widest = Math.Max(widest, x - BoxGap);
                }
                foreach (var gone in _rowOf.Keys.Where(k => !placed.Contains(k)).ToList())
                    _rowOf.Remove(gone);
                _size = new Size(widest + Pad, y + rowHeight + Pad);
                if (s_topDown)
                    Mirror();
                UpdateBars(); // the scrolling boxes' bars where they are now
                using (Perf.Time("layout: matches"))
                    FindMatches();
                LaidOut?.Invoke(); // the endpoints windows open
                NoteSplitShown();
                return;
            }

        }

        // The search: the rows of functions with the text in their names (the whole name: namespace,
        // class, function), marked; one of them is the current one, to go through them.
        internal static Brush SearchFill => Theme.Cached("ParallelStacksView.SearchFill", () => Freeze(new SolidColorBrush(Theme.C(0x70, 0xFF, 0xE0, 0x66))));
        static Brush LinksInBrush => Theme.Brush("Read");
        static Brush LinkChipFill => Theme.Brush("Header");
        static Pen LinkChipPen => Theme.Pen("Line", 1);
        static Brush SearchNowFill => Theme.Cached("ParallelStacksView.SearchNowFill", () => Freeze(new SolidColorBrush(Theme.C(0xB0, 0xFF, 0xB3, 0x47))));
        static Pen SearchNowPen => Theme.Cached("ParallelStacksView.SearchNowPen", () => Freeze(new Pen(Freeze(new SolidColorBrush(Theme.C(0xD9, 0x7A, 0x00))), 1.2)));
        string _search = "";
        bool _revealPending; // the search has no match yet (no boxes yet, or the function not called yet): opened when one comes
        bool _searchInLibraries; // the name was found in hidden libraries only: those rows are shown until the search changes
        int _searchLibraryRows, _searchHiddenFunctions; // the matches in hidden libraries, in hidden functions

        /// <summary>What the search leaves out or shows although it is hidden, in words; "" for nothing.</summary>
        public string SearchHint => _search.Length == 0 ? "" : string.Join(" ", new[]
        {
            _searchInLibraries && _searchLibraryRows > 0 ? $"\"{_search}\" is in hidden libraries only: shown for this search." : "",
            !_searchInLibraries && _searchLibraryRows > 0 ? $"\"{_search}\": {_searchLibraryRows} more in hidden libraries (check them under Libraries)." : "",
            _searchHiddenFunctions > 0 ? $"\"{_search}\": {_searchHiddenFunctions} more in hidden functions (Restore hidden functions)." : "",
        }.Where(t => t.Length > 0));

        readonly List<(Box Box, int Row)> _matches = new List<(Box, int)>();
        int _matchAt;

        /// <summary>The search changed, or the match it is at.</summary>
        public event EventHandler? SearchChanged;

        /// <summary>"3 of 17", "no match", "hidden" (in hidden functions only), or "" without a search.</summary>
        public string SearchStatus
        {
            get
            {
                if (_search.Length == 0)
                    return "";
                int elsewhere = HiddenMatchKinds().Count();
                // Short (the field's room): "2 of 5 +1" (+1: a thread with matches but no box, Enter goes on to it).
                string more = elsewhere > 0 ? $" +{elsewhere}" : "";
                return _matches.Count > 0 ? $"{_matchAt + 1} of {_matches.Count}{more}" : elsewhere > 0 ? $"0 of 0 +{elsewhere}" : _searchHiddenFunctions > 0 ? "hidden" : "no match";
            }
        }

        // Threads with matches whose box is not in the workspace (the list's order): Enter or Next goes on to them (matches in a thread without a box could not be reached).
        IEnumerable<string> HiddenMatchKinds() => SearchKindMatches.Keys.Where(k => !HasBox(k)).OrderBy(k => k, StringComparer.Ordinal);

        // The next thread with matches but no box: its box added, its matches opened, the first one shown.
        bool RevealNextMatchKind()
        {
            string? kind = HiddenMatchKinds().FirstOrDefault();
            if (kind == null)
                return false;
            EnsurePicked(kind);
            // Its box is there now, but for a page that comes later: its matches opened then. (Always left on, it stood until the next
            // page: closing the box brought it back.)
            _revealPending = !HasBox(kind);
            Reveal();
            ExpandedChanged?.Invoke(this, EventArgs.Empty);
            InvalidateMeasure();
            Replay();
            int first = _matches.FindIndex(m => m.Box.Kind == kind);
            _matchAt = Math.Max(0, first);
            InvalidateVisual();
            ShowMatch();
            RevealKind(kind);
            return true;
        }

        /// <summary>
        /// The text looked for in the functions' names (not case-sensitive). Setting it opens the
        /// boxes and folded calls the matches are in, marks them and goes to the first.
        /// </summary>
        public string Search
        {
            get => _search;
            set
            {
                _search = (value ?? "").Trim();
                _matchAt = 0;
                if (_searchInLibraries)
                {
                    _searchInLibraries = false;
                    _librariesVersion++; // the rows of the search before hidden again
                }
                UpdateSearchKinds(_pageStory);
                KindsChanged?.Invoke(this, EventArgs.Empty);
                _revealPending = _search.Length > 0 && !_boxes.Any(b => (b.AllRows ?? b.Rows).Any(r => RowMatches(b, r.Index, r.Leaf)));
                if (_search.Length > 0)
                    Reveal();
                Layout();
                ExpandedChanged?.Invoke(this, EventArgs.Empty);
                InvalidateMeasure();
                InvalidateVisual();
                Replay();
                ShowMatch();
                if (_search.Length > 0 && _matches.Count == 0)
                    RevealNextMatchKind(); // only in threads without a box: the first of them added
            }
        }

        /// <summary>To the next match (1) or the one before (-1), around the ends.</summary>
        public void SearchStep(int by)
        {
            // Matches folded away since the search was typed (by hand, or Collapse all): opened again,
            // else the step went only through the ones still shown, or nowhere.
            if (_search.Length > 0 && _boxes.Sum(b => (b.AllRows ?? b.Rows).Count(r => RowMatches(b, r.Index, r.Leaf))) > _matches.Count)
            {
                Reveal();
                ExpandedChanged?.Invoke(this, EventArgs.Empty);
                InvalidateMeasure();
                Replay();
            }
            // None here, or past the last one: on to a thread with matches but no box.
            if ((_matches.Count == 0 || by > 0 && _matchAt == _matches.Count - 1) && RevealNextMatchKind())
                return;
            if (_matches.Count == 0)
                return;
            _matchAt = ((_matchAt + by) % _matches.Count + _matches.Count) % _matches.Count;
            InvalidateVisual();
            ShowMatch();
        }

        void ShowMatch()
        {
            if (_matchAt < _matches.Count)
            {
                var (box, row) = _matches[_matchAt];
                ShowRowInBox(box, row);
                // After the layout pass (the page may just have grown): then it can be scrolled to.
                var area = new Rect(box.Area.X - 40, RowTop(box, row) - 60, box.Area.Width + 80, RowHeight + 120);
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => BringIntoView(area)));
            }
            SearchChanged?.Invoke(this, EventArgs.Empty);
        }

        bool NameMatches(CallTreeNode n) => n.Function.IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0;

        // A match that is a row, or one when what is above it is opened (not one of a hidden library).
        bool RowMatches(Box b, int index, Leaf? leaf) => RowNamed(b, index, leaf) && !RowHiddenByLibrary(b, index, leaf);

        bool RowNamed(Box b, int index, Leaf? leaf) => leaf == null
            ? NameMatches(b.Frames[index])
            : leaf.More == 0 && (leaf.Chain.Any(NameMatches) || NameMatches(leaf.Node) || leaf.Name.IndexOf(_search, StringComparison.OrdinalIgnoreCase) >= 0);

        // The matches now shown, from the top of the page.
        void FindMatches()
        {
            _matches.Clear();
            if (_search.Length == 0)
                return;
            foreach (var b in _boxes.Where(b => !b.Hidden))
                for (int row = 0; row < b.Rows.Count; row++)
                    if (RowMatches(b, b.Rows[row].Index, b.Rows[row].Leaf))
                        _matches.Add((b, row));
            _matches.Sort((x, y) =>
            {
                int byY = RowTop(x.Box, x.Row).CompareTo(RowTop(y.Box, y.Row));
                return byY != 0 ? byY : x.Box.Area.X.CompareTo(y.Box.Area.X);
            });
            _matchAt = Math.Min(_matchAt, Math.Max(0, _matches.Count - 1));
        }

        // Opens what hides a match: the folded calls of each box with one (all of the box's), and
        // the folded frames of the boxes on the way to it (their boxes were not shown).
        void Reveal() => Reveal(RowMatches);

        void Reveal(Func<Box, int, Leaf?, bool> wanted)
        {
            var parent = new Dictionary<Box, Box>();
            foreach (var b in _boxes)
                foreach (var c in b.AllChildren ?? b.Children)
                    parent[c] = b;
            for (int round = 0; round < 6; round++)
            {
                int before = _expanded.Count + _foldedFrames.Count + _openedChains.Count + _openedFrames.Count + _idleOpen.Count + _stubOpen.Count + _treeOpened.Count;
                foreach (var b in _boxes.Where(b => (b.AllRows ?? b.Rows).Any(r => wanted(b, r.Index, r.Leaf))))
                {
                    if (b.Tree)
                        OpenWayTo(b, wanted); // not all of a tree of thousands of calls: the calls above the matches
                    else
                    {
                        _expanded.UnionWith(b.Foldable);
                        _openedChains.UnionWith(b.FrameFoldable.Where(_chainKeys.Contains));
                        _openedFrames.UnionWith(b.FrameFoldable.Where(k => !_chainKeys.Contains(k)));
                    }
                    for (var up = b; up != null; up = parent.TryGetValue(up, out var p) ? p : null)
                    {
                        _foldedFrames.RemoveWhere(k => k.StartsWith(up.Key + "|", StringComparison.Ordinal));
                        if (up != b)
                            _idleOpen.Add(up.Key); // an idle box: its parents' chips opened
                        _stubOpen.Add(up.Key);
                        if (up.Root == up && up.TreeBoxes >= CardBoxes)
                        {
                            _treeOpened.Add(up.Key); // a card: its tree shown
                            _treeFolded.Remove(up.Key);
                        }
                    }
                }
                Layout();
                if (_expanded.Count + _foldedFrames.Count + _openedChains.Count + _openedFrames.Count + _idleOpen.Count + _stubOpen.Count + _treeOpened.Count == before && round > 0)
                    break;
            }
        }

        // From top to bottom the whole page: the bands in the other order (the exe with main on top),
        // in a band its header, then the starters, then the trees, each root on top and what its
        // threads go on to below it; a namespace's header above its trees. The layout is made as a
        // stack grows and turned over here, band by band.
        void Mirror()
        {
            const double head = GroupHeight + GroupGap;
            IEnumerable<Box> All(Box b) => new[] { b }.Concat((b.AllChildren ?? b.Children).SelectMany(All));
            // A band's boxes: the ones laid out in it (a root's started kinds can be another band's).
            // Where each band ended: taken before any header is moved.
            var ends = Enumerable.Range(0, _groups.Count).Select(i => (i + 1 < _groups.Count ? _groups[i + 1].Header.Y : _size.Height - Pad) - BandGap).ToList();
            double End(int i) => ends[i];
            var inBand = Enumerable.Range(0, _groups.Count).Select(i => _boxes.Where(x => !x.Hidden &&
                x.Area.Y >= _groups[i].Header.Y && x.Area.Bottom <= End(i) + 1).ToList()).ToList();
            double cursor = Pad;
            for (int i = _groups.Count - 1; i >= 0; i--)
            {
                var band = _groups[i];
                double a = band.Header.Y;
                if (_collapsed.Contains(band.Key))
                {
                    band.Header = new Rect(band.Header.X, cursor, band.Header.Width, GroupHeight);
                    cursor += head;
                    continue;
                }
                double b = End(i);
                double at = cursor;
                double Turned(double y, double height) => at + head + (b - (y + height));
                var boxes = inBand[i];
                foreach (var box in boxes)
                    box.Area = new Rect(box.Area.X, Turned(box.Area.Y, box.Area.Height), box.Area.Width, box.Area.Height);
                band.Bus = Turned(band.Bus, 0);
                foreach (var g in band.Children)
                {
                    var own = AllRoots(g).SelectMany(All).Distinct().Where(boxes.Contains).ToList();
                    if (_collapsed.Contains(g.Key) || own.Count == 0)
                    {
                        g.Header = new Rect(g.Header.X, Turned(g.Header.Y, g.Header.Height), g.Header.Width, g.Header.Height);
                        continue;
                    }
                    // Its header where its trees began, the trees below it (where the header was turned to).
                    double first = own.Min(x => x.Area.Y);
                    foreach (var box in own)
                        box.Area = new Rect(box.Area.X, box.Area.Y + head, box.Area.Width, box.Area.Height);
                    g.Header = new Rect(g.Header.X, first, g.Header.Width, g.Header.Height);
                }
                band.Header = new Rect(band.Header.X, cursor, band.Header.Width, GroupHeight);
                cursor += b - a + BandGap;
            }
        }

        static IEnumerable<Box> Subtree(Box b) => new[] { b }.Concat(b.Children.SelectMany(Subtree));

        // A tree as narrow as it gets: subtrees are pushed together until their outlines meet (not
        // their whole widths: a box with wide children had its neighbours a box's width away). A
        // box's children stand right above it; where a neighbour beside it is a little higher, they
        // are raised past that one, so they can stand above it too: the page grows in height, not
        // in width. Past a much higher neighbour they are not raised (they stood far above their box).
        const double RaiseMost = 4 * RowHeight, OutlineClear = 10;
        static void Measure(Box root)
        {
            // Its subtree's boxes (with their endpoints) and the room of its arrows: x from the
            // subtree's left, y up from its box's bottom.
            List<Rect> Outline(Box b)
            {
                var all = new List<Rect>();
                for (int i = 0; i < b.Children.Count; i++)
                {
                    var c = b.Children[i];
                    double reach = c.Height;
                    foreach (int n in new[] { i - 1, i + 1 })
                        if (n >= 0 && n < b.Children.Count && b.Children[n].Height > reach && b.Children[n].Height - c.Height <= RaiseMost)
                            reach = b.Children[n].Height;
                    c.ChildRise = reach + VGap;
                    var o = Outline(c);
                    double at = 0;
                    foreach (var mine in o)
                        foreach (var other in all)
                            if (mine.Top < other.Bottom + OutlineClear && other.Top < mine.Bottom + OutlineClear)
                                at = Math.Max(at, other.Right + HGap - mine.Left);
                    c.Offset = at;
                    all.AddRange(o.Select(t => new Rect(t.X + at, t.Y, t.Width, t.Height)));
                }
                double boxLeft = 0;
                if (b.Children.Count > 0)
                {
                    // Centered over its children's boxes; its arrows' room: up from its box to them.
                    Box first = b.Children[0], last = b.Children[b.Children.Count - 1];
                    double from = first.Offset + first.BoxX, to = last.Offset + last.BoxX + last.Width;
                    boxLeft = (from + to) / 2 - b.Width / 2;
                    for (int i = 0; i < all.Count; i++)
                        all[i] = new Rect(all[i].X, all[i].Y + b.ChildRise, all[i].Width, all[i].Height);
                    double left = Math.Min(boxLeft, from + first.Width / 2), right = Math.Max(boxLeft + b.Width, to - last.Width / 2);
                    all.Add(new Rect(left, b.Height, right - left, b.ChildRise - b.Height));
                }
                all.Add(new Rect(boxLeft, 0, b.Width, b.Height));
                double min = all.Min(t => t.Left);
                b.BoxX = boxLeft - min;
                foreach (var c in b.Children)
                    c.Offset -= min;
                for (int i = 0; i < all.Count; i++)
                    all[i] = new Rect(all[i].X - min, all[i].Y, all[i].Width, all[i].Height);
                b.SubtreeWidth = all.Max(t => t.Right);
                b.SubtreeHeight = all.Max(t => t.Bottom);
                return all;
            }
            root.ChildRise = root.Height + VGap;
            Outline(root);
        }

        static void Position(Box b, double left, double bottom)
        {
            b.Area = new Rect(left + b.BoxX, bottom - b.Height, b.Width, b.Height);
            foreach (var c in b.Children)
                Position(c, left + c.Offset, bottom - b.ChildRise);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            foreach (var bar in _bars.Values)
                bar.Bar.Measure(bar.Area.Size);
            return _message != null ? new Size(600, 100) : _size;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            foreach (var bar in _bars.Values)
                bar.Bar.Arrange(bar.Area);
            return finalSize;
        }

        // The scroll bars of the boxes whose rows scroll (by box key; WPF's own, not drawn ones). The
        // page draws the rows; a bar's value is its box's ScrollY.
        readonly Dictionary<string, (System.Windows.Controls.Primitives.ScrollBar Bar, Rect Area)> _bars =
            new Dictionary<string, (System.Windows.Controls.Primitives.ScrollBar, Rect)>(StringComparer.Ordinal);
        readonly List<System.Windows.Controls.Primitives.ScrollBar> _barOrder = new List<System.Windows.Controls.Primitives.ScrollBar>();
        bool _settingBars;

        // After a layout: a bar for each scrolling box shown, where its rows are; the others' gone.
        void UpdateBars()
        {
            var wanted = _boxes.Where(b => !b.Hidden && b.Scrolls).ToList();
            var wide = _boxes.Where(b => !b.Hidden && b.ScrollsX).ToList();
            foreach (var key in _bars.Keys.Where(k => k.EndsWith(SideBar, StringComparison.Ordinal)
                ? !wide.Any(b => b.Key + SideBar == k) : !wanted.Any(b => b.Key == k)).ToList())
            {
                _barOrder.Remove(_bars[key].Bar);
                RemoveVisualChild(_bars[key].Bar);
                RemoveLogicalChild(_bars[key].Bar);
                _bars.Remove(key);
            }
            foreach (var b in wanted)
            {
                if (!_bars.TryGetValue(b.Key, out var bar))
                {
                    string key = b.Key;
                    var made = new System.Windows.Controls.Primitives.ScrollBar { Orientation = Orientation.Vertical, Cursor = Cursors.Arrow };
                    made.ValueChanged += (s, e) =>
                    {
                        if (!_settingBars && _boxes.FirstOrDefault(x => x.Key == key && x.Scrolls) is Box box)
                            ScrollBox(box, e.NewValue);
                    };
                    AddLogicalChild(made);
                    _barOrder.Add(made);
                    AddVisualChild(made);
                    bar = (made, Rect.Empty);
                }
                var rows = RowsArea(b);
                bar.Area = new Rect(b.Area.Right - BarRoom, rows.Top + 1, BarRoom - 1, Math.Max(0, rows.Height - 1));
                _bars[b.Key] = bar;
                SetBar(b);
            }
            foreach (var b in wide)
            {
                // Under its rows, as wide as they are (left of the other bar).
                if (!_bars.TryGetValue(b.Key + SideBar, out var bar))
                {
                    string key = b.Key;
                    var made = new System.Windows.Controls.Primitives.ScrollBar { Orientation = Orientation.Horizontal, Cursor = Cursors.Arrow };
                    made.ValueChanged += (s, e) =>
                    {
                        if (!_settingBars && _boxes.FirstOrDefault(x => x.Key == key && x.ScrollsX) is Box box)
                            ScrollBoxX(box, e.NewValue);
                    };
                    AddLogicalChild(made);
                    _barOrder.Add(made);
                    AddVisualChild(made);
                    bar = (made, Rect.Empty);
                }
                // Inside the frame (a stuck or late box's is 2 px: the bar lay over its right edge).
                double barRight = b.Scrolls ? RowsRight(b) : b.Area.Right - 1.5;
                bar.Area = new Rect(b.Area.X + 1.5, RowsBottom(b), Math.Max(0, barRight - b.Area.X - 1.5), HBarRoom - 1);
                _bars[b.Key + SideBar] = bar;
                SetBar(b);
            }
            InvalidateMeasure();
            InvalidateArrange();
        }

        // A bar's range and value from its box (its rows scrolled by the wheel, a search, a layout).
        const string SideBar = "|sideways";
        void SetBar(Box b)
        {
            if (_bars.TryGetValue(b.Key + SideBar, out var side))
            {
                _settingBars = true;
                try
                {
                    double view = TreeArea(b).Width;
                    side.Bar.Minimum = 0;
                    side.Bar.Maximum = b.ExtraX;
                    side.Bar.ViewportSize = view;
                    side.Bar.SmallChange = 3 * OpenIndent;
                    side.Bar.LargeChange = Math.Max(OpenIndent, view - 3 * OpenIndent);
                    side.Bar.Value = b.ScrollX;
                }
                finally
                {
                    _settingBars = false;
                }
            }
            if (!_bars.TryGetValue(b.Key, out var bar))
                return;
            _settingBars = true;
            try
            {
                bar.Bar.Minimum = 0;
                bar.Bar.Maximum = MaxScroll(b);
                bar.Bar.ViewportSize = b.RowsView;
                bar.Bar.SmallChange = 3 * RowHeight;
                bar.Bar.LargeChange = Math.Max(RowHeight, b.RowsView - 2 * RowHeight);
                bar.Bar.Value = b.ScrollY;
            }
            finally
            {
                _settingBars = false;
            }
        }

        // The drawing's time too (it was not measured: a slow page looked fast in the text).
        double _renderMs, _maxRenderMs, _replayMs, _maxReplayMs;
        long _replays;
        /// <summary>How long the page's last drawing took (ms).</summary>
        public double LastDrawMs => _renderMs;
        long _renders;
        protected override void OnRender(DrawingContext dc)
        {
            // The pulsing marks are made once: in the theme now.
            var live = Theme.Color("Read");
            foreach (var pulsing in new[] { _pulseFill, (SolidColorBrush)_pulsePen.Brush })
                if (pulsing.Color != live)
                    pulsing.Color = live;
            NewCounts();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            if (_flash != null)
                _flash.Drawn = false;
            _hot.Clear();
            _boxVisualsUsed = 0;
            using (var top = _topLayer.RenderOpen())
            {
                if ((TestSkip & 1) != 0)
                {
                    // For tests: the page's own drawing (lines, arrows, headers) left out, its boxes kept.
                    var page = new DrawingGroup();
                    using (var pageContext = page.Open())
                        RenderPage(pageContext, top);
                    dc.DrawRectangle(Background, null, new Rect(0, 0, Math.Max(ActualWidth, DesiredSize.Width), Math.Max(ActualHeight, DesiredSize.Height)));
                }
                else
                    RenderPage(dc, top);
                // A link's target: the ring closing in on it, over all boxes (where its row is shown).
                if (_flash is { Drawn: true } flash)
                    top.DrawRectangle(null, flash.Ring, Rect.Empty, flash.Closing);
                DrawTrail(top);
            }
            for (int i = (TestSkip & 2) != 0 ? 0 : _boxVisualsUsed; i < _boxVisuals.Count; i++)
                using (_boxVisuals[i].RenderOpen()) { } // boxes gone: empty (for tests: all)
            DrawHover();
            if ((TestSkip & 4) != 0)
            {
                using (_topLayer.RenderOpen()) { }
                using (_hoverLayer.RenderOpen()) { }
            }
            _renderMs = clock.Elapsed.TotalMilliseconds;
            _maxRenderMs = Math.Max(_maxRenderMs, _renderMs);
            _renders++;
        }

        void RenderPage(DrawingContext dc, DrawingContext over)
        {
            long drawAt = Perf.Now;
            void DrawPart(string name) // the time of each part (THREADINSIGHT_PERF)
            {
                Perf.AddTicks("draw: " + name, Perf.Now - drawAt);
                drawAt = Perf.Now;
            }
            // Before the groups' headers are drawn (their buttons): cleared after them, the buttons were never there.
            _initButtons.Clear();
            _nameAreas.Clear();
            _rowMenus.Clear();
            _closeButtons.Clear();
            _linkChips.Clear();
            _linksInChips.Clear();
            _deeperChips.Clear();
            _idleChips.Clear();
            _cardChips.Clear();
            _idleRootChips.Clear();
            _toggles.Clear();
            _boxButtons.Clear();
            _boxExpandAll.Clear();
            _ioButtons.Clear();
            _menus.Clear();
            double width = Math.Max(ActualWidth, DesiredSize.Width), height = Math.Max(ActualHeight, DesiredSize.Height);
            dc.DrawRectangle(Background, null, new Rect(0, 0, width, height));
            double dpi = Dpi();
            if (_message != null)
            {
                dc.DrawText(Text(_message, Font, 12.5, DimTextBrush, dpi), new Point(Pad, Pad));
                return;
            }

            // Who started whom: from the starter's root down into the gap below the roots, across, and up
            // into the started kind's root; one lane per arrow, the label beside the end.
            // In the start tree: from above the starter's tree (a line along its top) up to the roots of
            // the kinds it started, the label beside each.
            foreach (var kv in _startKids.Where(kv => !kv.Key.Hidden && kv.Value.Count > 0))
            {
                var starter = kv.Key;
                // up: -1 as a stack grows (what a box goes on to is above it), +1 from top to bottom (below it).
                double up = s_topDown ? 1 : -1;
                double top = s_topDown ? Subtree(starter).Max(b => b.Area.Bottom) : Subtree(starter).Min(b => b.Area.Top), bus = top + 14 * up;
                double cx = starter.Area.Left + starter.Area.Width / 2;
                var tips = kv.Value.Select(k => k.Area.Left + k.Area.Width / 2).ToList();
                dc.DrawLine(StartPen, new Point(cx, top + up), new Point(cx, bus));
                dc.DrawEllipse(StartBrush, null, new Point(cx, top + up), 2.5, 2.5);
                dc.DrawLine(StartPen, new Point(Math.Min(cx, tips.Min()), bus), new Point(Math.Max(cx, tips.Max()), bus));
                foreach (var k in kv.Value)
                {
                    var tip = new Point(k.Area.Left + k.Area.Width / 2, s_topDown ? k.Area.Top - 1 : k.Area.Bottom + 1);
                    dc.DrawLine(StartPen, new Point(tip.X, bus), tip);
                    DrawHead(dc, StartBrush, new Point(tip.X, bus), tip);
                    var st = _starts.FirstOrDefault(x => x.FromBox == starter && x.ToBox == k);
                    if (st == null)
                        continue; // another tree of a started kind: its arrow, the label at the first
                    var label = Text($"started{(st.Count > 1 ? $" ×{st.Count}" : "")}{(st.Site.Length > 0 ? " in " + st.Site : "")}", Font, 10.5, StartBrush, dpi);
                    double ly = (bus + tip.Y) / 2 - label.Height / 2;
                    dc.DrawRectangle(Background, null, new Rect(tip.X + 4, ly, label.Width + 4, label.Height));
                    dc.DrawText(label, new Point(tip.X + 6, ly));
                }
            }

            // A band's starts from its bottom: from the starter (or its copy) up to the band's line (one
            // lane per starter), along it, and up to the started kind's root (to its column's header
            // when that is closed), around boxes in the way; the label beside the end.
            int channels = 0;
            foreach (var band in _groups.Where(g => !_collapsed.Contains(g.Key)))
            {
                var lanes = new Dictionary<Box, double>();
                foreach (var (from, to, st) in band.Links.Where(l => !l.From.Hidden).OrderBy(l => l.From.Area.X).ThenBy(l => l.To.Area.X))
                {
                    if (!lanes.TryGetValue(from, out double lane))
                        lanes[from] = lane = band.Bus + (s_topDown ? 6 - lanes.Count * 6 : -6 + lanes.Count * 6);
                    double fx = from.Area.Left + from.Area.Width / 2;
                    var column = band.Children.FirstOrDefault(g => AllRoots(g).Contains(to));
                    Point tip = to.Hidden
                        ? new Point((column?.Header.Left ?? Pad) + 60, s_topDown ? (column?.Header.Top ?? band.Header.Bottom + 2) - 1 : (column?.Header.Bottom ?? band.Header.Bottom) + 1)
                        : new Point(to.Area.Left + to.Area.Width * 0.3, s_topDown ? to.Area.Top - 1 : to.Area.Bottom + 1);
                    var points = new List<Point> { new Point(fx, s_topDown ? from.Area.Bottom + 1 : from.Area.Top - 1), new Point(fx, lane) };
                    bool Blocked(double x, double ya, double yb) => Math.Min(ya, yb) is double y0 && Math.Max(ya, yb) is double y1 && (_boxes.Any(b => !b.Hidden && b != to && b.Area.Left - 3 < x && x < b.Area.Right + 3 && b.Area.Top < y1 && b.Area.Bottom > y0) ||
                        !s_topDown && band.Children.Any(g => g.Header.Left < x && x < g.Header.Right && g.Header.Top < y1 && g.Header.Bottom > y0)); // from top to bottom a header is between the starters and its trees: the line crosses it
                    if (!Blocked(tip.X, tip.Y, lane))
                        points.Add(new Point(tip.X, lane));
                    else
                    {
                        // Up along the left edge of the column and in under the target's row.
                        double channel = (column?.Header.Left ?? Pad + 24) - 8 - channels * 5, under = tip.Y + (10 + channels * 5) * (s_topDown ? -1 : 1);
                        channels++;
                        points.Add(new Point(channel, lane));
                        points.Add(new Point(channel, under));
                        points.Add(new Point(tip.X, under));
                    }
                    points.Add(tip);
                    for (int i = 0; i + 1 < points.Count; i++)
                        dc.DrawLine(StartPen, points[i], points[i + 1]);
                    dc.DrawEllipse(StartBrush, null, points[0], 2.5, 2.5);
                    DrawHead(dc, StartBrush, points[points.Count - 2], tip);
                    if (st == null)
                        continue; // another tree of a started kind: its line, the label at the first
                    var label = Text($"started{(st.Count > 1 ? $" ×{st.Count}" : "")}{(st.Site.Length > 0 ? " in " + st.Site : "")}", Font, 10.5, StartBrush, dpi);
                    double labelY = s_topDown ? tip.Y - 4 - label.Height : tip.Y + 4;
                    dc.DrawRectangle(Background, null, new Rect(tip.X + 4, labelY, label.Width + 4, label.Height));
                    dc.DrawText(label, new Point(tip.X + 6, labelY));
                }
            }

            // The workspace's line of links: what ran before and after main, per module (the functions hidden everywhere
            // are in the Libraries pane).
            if (_initExitCount.Count > 0 && ShowInitStrip)
            {
                double lx = Pad;
                var lead = Text("Static initialization:", Font, 11, DimTextBrush, dpi);
                dc.DrawText(lead, new Point(lx, Pad + (InitStripHeight - 6 - lead.Height) / 2));
                lx += lead.Width + 10;
                foreach (var (moduleKey, count) in _initExitCount.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).Select(kv => (kv.Key, kv.Value)))
                {
                    int marked = _initExit.Count(c => string.Equals(InitExit.ModuleKey(c.Module), moduleKey, StringComparison.OrdinalIgnoreCase) && c.Notable);
                    var link = Text($"{moduleKey} ({count}{(marked > 0 ? $", {marked} marked" : "")}) …", Font, 11, LinksInBrush, dpi);
                    var linkAt = new Point(lx, Pad + (InitStripHeight - 6 - link.Height) / 2);
                    var linkArea = new Rect(lx - 3, linkAt.Y - 1, link.Width + 6, link.Height + 2);
                    dc.DrawText(link, linkAt);
                    _initButtons.Add((linkArea, moduleKey));
                    string module = moduleKey;
                    _hot.Add((() => _hoverInit == module, d => Underline(d, link, linkAt, LinksInBrush)));
                    lx += link.Width + 16;
                }
            }
            // The groups' headers: module (exe, dll), in it the namespaces; a click opens or closes one.
            foreach (var g in _groups.SelectMany(g => new[] { g }.Concat(_collapsed.Contains(g.Key) ? Enumerable.Empty<Group>() : g.Children)))
            {
                var all = AllRoots(g).SelectMany(r => r.Threads).Select(t => t.Id).Distinct().Count();
                int kinds = AllRoots(g).Where(r => !r.Unseen).Select(r => r.Kind).Distinct().Count();
                bool closed = _collapsed.Contains(g.Key);
                dc.DrawRoundedRectangle(g.Level == 0 ? GroupFill : SubGroupFill, null, g.Header, 3, 3);
                var title = Text((closed ? "▸ " : "▾ ") + (g.Level == 0 ? "module " : "") + g.Title, BoldFont, g.Level == 0 ? 12.5 : 11.5, TextBrush, dpi);
                var titleAt = new Point(g.Header.X + 8, g.Header.Y + (GroupHeight - title.Height) / 2);
                dc.DrawText(title, titleAt);
                var group = g;
                _hot.Add((() => group.Key == _hoverGroup, d => Underline(d, title, titleAt, TextBrush)));
                // Threads without a slot are on no page (asio's echo server: 1200 connection threads,
                // 511 shown): said on the first module, they have no module of their own.
                bool notSeen = NotSeenThreads > 0 && g == _groups[0];
                var detail = Text($"{kinds} thread kind{(kinds == 1 ? "" : "s")} · {all} thread{(all == 1 ? "" : "s")} now" +
                    (notSeen ? $" · ⚠ {NotSeenThreads:N0} more not seen (no free slot)" : "") +
                    (g == _groups[0] && QuietThreads.Count > 0 ? $" · {QuietCount} without recorded calls" : ""),
                    Font, 11, notSeen ? WarningBrush : DimTextBrush, dpi);
                dc.DrawText(detail, new Point(g.Header.X + 8 + title.Width + 14, g.Header.Y + (GroupHeight - detail.Height) / 2));
                _groupChipLeft[g.Key] = g.Header.X + 8 + title.Width + 14 + detail.Width + 18;
                // Its calls before and after main: in the Threads view, a box of its own.
            }

            // A group's idle trees left out: a chip in its header shows or hides them.
            foreach (var g in _groups.SelectMany(g => new[] { g }.Concat(_collapsed.Contains(g.Key) ? Enumerable.Empty<Group>() : g.Children)))
                if (!ShowIdle && !_collapsed.Contains(g.Key) && _idleRootCount.TryGetValue(g.Key, out int idleTrees) && idleTrees > 0)
                {
                    bool shown = _idleRootsOpen.Contains(g.Key);
                    int waiting = _idleRootThreads.TryGetValue(g.Key, out int w) ? w : 0;
                    var t = Text((shown ? $"▾ hide {idleTrees} idle tree{(idleTrees == 1 ? "" : "s")}" : $"▸ {idleTrees} idle tree{(idleTrees == 1 ? "" : "s")}") +
                        (waiting > 0 ? $" · {waiting} thread{(waiting == 1 ? "" : "s")} waiting" : ""), Font, 10.5, LinksInBrush, dpi);
                    double x = _groupChipLeft.TryGetValue(g.Key, out double left0) ? left0 : g.Header.X + 300;
                    var chipArea = new Rect(x, g.Header.Y + (GroupHeight - (IdsHeight - 3)) / 2, t.Width + 10, IdsHeight - 3);
                    dc.DrawRoundedRectangle(LinkChipFill, LinkChipPen, chipArea, 3, 3);
                    dc.DrawText(t, new Point(chipArea.X + 5, chipArea.Y + (chipArea.Height - t.Height) / 2));
                    _idleRootChips.Add((chipArea, g.Key));
                }

            // The arrows up from a box to the boxes its threads go on to, spread over its top.
            foreach (var b in _boxes.Where(b => !b.Hidden))
                for (int i = 0; i < b.Children.Count; i++)
                {
                    var c = b.Children[i];
                    var from = new Point(b.Area.Left + b.Area.Width * (i + 1) / (b.Children.Count + 1), s_topDown ? b.Area.Bottom : b.Area.Top);
                    var to = new Point(c.Area.Left + c.Area.Width / 2, s_topDown ? c.Area.Top - 1 : c.Area.Bottom + 1);
                    bool faded = Picked(c) ? Dimmed(c) : Idle(c);
                    // Straight up first, past the higher boxes beside it (the child may stand above one).
                    var bend = new Point(from.X, s_topDown ? Math.Max(from.Y, to.Y - VGap + 1) : Math.Min(from.Y, to.Y + VGap - 1));
                    if (bend.Y != from.Y)
                        dc.DrawLine(faded ? FadedArrowPen : ArrowPen, from, bend);
                    dc.DrawLine(faded ? FadedArrowPen : ArrowPen, bend, to);
                    DrawHead(dc, faded ? FadedArrowBrush : ArrowBrush, bend, to);
                }

            var page = dc;
            // The rows drawn: a window's height above and below the window (scrolling within it needs no draw).
            if (!DrawAll && _viewport is Rect window)
            {
                _drawnTop = window.Top - window.Height;
                _drawnBottom = window.Bottom + window.Height;
            }
            else
                _drawnTop = _drawnBottom = double.NaN;
            DrawPart("before the boxes");
            foreach (var b in _boxes.Where(b => !b.Hidden))
            {
                var boxContext = NextBoxVisual().RenderOpen();
                dc = boxContext; // the box into its own visual
                try
                {
                bool stuck = b.Ending.Any(t => t.Status.Stuck), overdue = !stuck && b.Ending.Any(t => t.Status.Overdue || t.Status.SlowCall);
                // Grey: in the picked thread's tree, the boxes it was not in.
                bool active = Active(b), faded = (Picked(b) ? Dimmed(b) : Idle(b)) && !b.Unseen;
                if ((TestSkip & 8) != 0)
                    faded = false; // for tests: no grey boxes
                // The workspace: a box no thread is in (lately) is not grey; its marker is red, as its thread box's in the tree.
                // The workspace: a box no thread is in (lately) is not grey; its marker is red, as its thread box's in the tree.
                bool ended = false;
                if (!Picked(b))
                {
                    ended = faded || !b.Unseen && (ProgramEnded || b.Threads.Count == 0 && (Kinds.FirstOrDefault(k => k.Kind == b.Kind)?.Dead ?? false));
                    faded = false;
                }
                dc.DrawRoundedRectangle(BoxFill, null, b.Area, 3, 3);
                var header = new Rect(b.Area.X, b.Area.Y, b.Area.Width, HeaderHeight);
                var title = Text(Header(b), BoldFont, 11.5, TextBrush, dpi);
                bool levels = b.Toggle.Any(t => t != 0), canOpen = b.Toggle.Any(t => t == 1), canFold = b.Toggle.Any(t => t == 2 || t == 3) || _stubOpen.Contains(b.Key);
                var closeArea = new Rect(b.Area.Right - 4 - 16, b.Area.Y + 2, 16, HeaderHeight - 4);
                // The title between the buttons on the left (marker, + − ⊞) and the × (and the alias) on the right: centred
                // over the box when it fits there, else moved right of the buttons and shortened (it ran over ⊞).
                double leftEnd = b.Area.X + 18;
                if (levels)
                {
                    double bx = b.Area.X + 20;
                    for (int i = 0; i < 2; i++)
                        bx += HeaderGlyph + 6 + 5;
                    leftEnd = bx - 3 + FoldGlyph.Width(HeaderGlyph, true) + 6;
                }
                double rightEnd = closeArea.X - 2 - (b.Alias.Length > 0 ? Text(b.Alias, Font, 10.5, DimTextBrush, dpi).Width + 6 : 0);
                // Its endpoints: a hard drive icon and their number left of its name (B2), a button as the ×; a click opens their
                // window. Not a chip ("⇄ 13" in a brown chip looked like the link chips to other threads).
                // "I/O 3" in a thin frame, not only an icon and a grey number (it was not seen as a button).
                var ioText = b.Io.Count > 0 && !b.Key.StartsWith("copy:", StringComparison.Ordinal) ? Text("I/O " + b.Io.Count.ToString(CultureInfo.InvariantCulture), Font, 10.5, TextBrush, dpi) : null;
                var ioArea = ioText == null ? Rect.Empty : new Rect(rightEnd - 4 - (IoIconSize.Width + 3 + ioText.Width) - 8, b.Area.Y + 2, IoIconSize.Width + 3 + ioText.Width + 8, HeaderHeight - 4);
                if (ioText != null)
                    rightEnd = ioArea.X - 2;
                // A deadlock of the threads here, in red after the title (shortened last: it is why the box is red).
                string deadlock = DeadlockText(b.Ending);
                if (b.Tree && b.Original == null && _notShown.TryGetValue(b.Kind, out long notShown))
                    deadlock += (deadlock.Length > 0 ? "  ·  " : "") + $"tree full: {notShown:N0} calls without a row";
                // Its threads' events lost (their rings overflowed): its counts and order have gaps.
                if (LostText(b) is { Length: > 0 } lostHere)
                    deadlock += (deadlock.Length > 0 ? "  ·  " : "") + lostHere;
                var deadlockText = deadlock.Length > 0 ? Text("  ·  " + deadlock, BoldFont, 11.5, StuckBrush, dpi) : null;
                double deadlockWidth = 0;
                if (deadlockText != null)
                {
                    Trim(deadlockText, Math.Max(20, rightEnd - leftEnd - 12));
                    deadlockWidth = deadlockText.WidthIncludingTrailingWhitespace;
                }
                Trim(title, Math.Max(20, rightEnd - leftEnd - 12 - deadlockWidth));
                double titleX = Math.Min(Math.Max(b.Area.X + (b.Area.Width - title.Width - deadlockWidth) / 2, leftEnd + 6), rightEnd - 6 - title.Width - deadlockWidth);
                var boxNow = b;
                FormattedText? selectedTitle = null;
                // Its header: the box's marker, title, ⊞ / ⊟, × and its name; under the mouse (hot) in the hover's colours.
                void DrawHeader(DrawingContext d, bool hot)
                {
                    if ((TestSkip & 16) != 0)
                        d.DrawRectangle(hot ? HoverHeaderFill : HeaderFill, null, header); // for tests: no clip
                    else
                    {
                        d.PushClip(new RectangleGeometry(boxNow.Area, 3, 3));
                        d.DrawRectangle(hot ? HoverHeaderFill : HeaderFill, null, header);
                        d.Pop();
                    }
                    d.DrawLine(BoxPen, new Point(boxNow.Area.Left, header.Bottom), new Point(boxNow.Area.Right, header.Bottom));
                    d.DrawRoundedRectangle(ended ? EndedMarkerFill : active && !ViewClock.Ended ? _pulseFill : IdleMarkerFill, ended ? EndedMarkerPen : active && !ViewClock.Ended ? _pulsePen : IdleMarkerPen,
                        new Rect(boxNow.Area.X + 7, boxNow.Area.Y + 6, 8, HeaderHeight - 12), 3, 3);
                    var titleAt = new Point(titleX, boxNow.Area.Y + 3);
                    if (hot && _selected is (string selected, null) && selected == boxNow.Key)
                    {
                        if (selectedTitle == null)
                        {
                            selectedTitle = Text(Header(boxNow), BoldFont, 11.5, Theme.Brush("OnAccent"), dpi);
                            Trim(selectedTitle, title.MaxTextWidth);
                        }
                        d.DrawRoundedRectangle(SelectedBar, null, new Rect(titleX - 3, titleAt.Y - 1, title.Width + 6, HeaderHeight - 4), 2, 2);
                        d.DrawText(selectedTitle, titleAt);
                    }
                    else
                        d.DrawText(title, titleAt);
                    if (deadlockText != null)
                        d.DrawText(deadlockText, new Point(titleX + title.Width, boxNow.Area.Y + 3));
                    // ⊞ / ⊟: all its folded calls opened, or folded again.
                    // One glyph: ⊞ while some of its calls are folded (opens them all), else ⊟ (folds them).
                    // Also a box with only rows that are open until folded (a chain of calls): ⊟ folds it to
                    // its first row (the boxes it goes on to with it), ⊞ opens all again.
                    // − / +: one level of its calls folded or opened (grey: nothing left to do).
                    if (levels)
                    {
                        double bx = boxNow.Area.X + 20;
                        // v opens one level, > folds one (as all fold controls).
                        foreach (var (open, can) in new[] { (true, canOpen), (false, canFold) })
                        {
                            var area = new Rect(bx - 3, boxNow.Area.Y + 2, HeaderGlyph + 6, HeaderHeight - 4);
                            // Quieter than the title: grey, thin; the text's colour under the mouse; light
                            // grey when there is nothing to do. v as high as > next to it.
                            FoldGlyph.Draw(d, area, open, !can ? HeaderGlyphOffBrush : hot ? TextBrush : DimTextBrush, HeaderGlyph, thickness: 1.25, even: true);
                            // Also when there is nothing to do (grey): a click on it is a click on the button, not on the
                            // header (that opened the threads' list).
                            if (!hot)
                                _boxButtons.Add((area, boxNow.Key, open));
                            bx = area.Right + 5;
                        }
                        // Two v: all its calls opened, every level; all open: two > fold them all again.
                        var allArea = new Rect(bx - 3, boxNow.Area.Y + 2, FoldGlyph.Width(HeaderGlyph, true) + 6, HeaderHeight - 4);
                        FoldGlyph.Draw(d, allArea, canOpen, hot ? TextBrush : DimTextBrush, HeaderGlyph * 0.8, doubled: true, thickness: 1.25);
                        if (!hot)
                            _boxExpandAll.Add((allArea, boxNow.Key, canOpen));
                    }
                    // × at the right: the box closed (what was seen in it forgotten; it comes back when called again).
                    bool closeHot = hot && _hoverClose == boxNow.Key;
                    if (closeHot)
                        d.DrawRoundedRectangle(Theme.Brush("BadLine"), null, closeArea, 3, 3);
                    AppIcon.Draw(d, "Close", new Point(closeArea.X + (closeArea.Width - 12) / 2, boxNow.Area.Y + (HeaderHeight - 12) / 2), 12, closeHot ? Brushes.White : DimTextBrush);
                    if (ioText != null)
                    {
                        d.DrawRoundedRectangle(hot && _hoverIo == boxNow.Key ? Theme.Brush("Selected") : null, IoButtonPen, ioArea, 3, 3);
                        AppIcon.Draw(d, "Io", new Point(ioArea.X + 4, Math.Round(ioArea.Y + (ioArea.Height - IoIconSize.Height) / 2)), IoIconSize.Width, TextBrush);
                        d.DrawText(ioText, new Point(ioArea.X + 4 + IoIconSize.Width + 3, ioArea.Y + (ioArea.Height - ioText.Height) / 2));
                    }
                    // Its name in the anonymized text ("box (L7)"): to tell which box a saved text means.
                    if (boxNow.Alias.Length > 0)
                    {
                        var alias = Text(boxNow.Alias, Font, 10.5, DimTextBrush, dpi);
                        d.DrawText(alias, new Point(closeArea.X - 4 - alias.Width, boxNow.Area.Y + (HeaderHeight - alias.Height) / 2));
                    }
                }
                DrawHeader(dc, false);
                _closeButtons.Add((closeArea, b));
                if (ioText != null)
                    _ioButtons.Add((ioArea, b));
                _hot.Add((() => boxNow.Key == _hover || boxNow.Key == _hoverClose || boxNow.Key == _hoverIo || _selected is (string key, null) && key == boxNow.Key, d =>
                {
                    DrawHeader(d, true);
                    d.DrawRoundedRectangle(null, HoverPen, boxNow.Area, 3, 3);
                }));
                // The threads seen in it: blue while one is there, grey when not (not pulsing).
                double cx = b.Area.X + TextPad, cy = header.Bottom + 2;
                double namesFrom = b.IdLines > 0 && b.Original == null && !b.PathStub ? cx : double.NaN; // the columns' names: right of its threads' label
                if (b.Original != null || b.PathStub)
                {
                    // A copy, a box threads pass through: one line.
                }
                else if (b.Chip)
                {
                    // Its threads: their number (one: its name), the picked one, how many are there now; a click lists them to
                    // pick one and offers a box per thread or one box again.
                    int now = b.Ids.Count(x => x.Here);
                    bool picked = b.Ids.Count > 1 && b.Ids.Any(x => x.Id == _only);
                    string label = b.Ids.Count == 1 ? "Thread: " + LabelText(b.Ids[0].Id)
                        : picked ? $"Threads: {b.Ids.Count} · only {LabelText(_only)}"
                        : $"Threads: {b.Ids.Count}" + (now > 0 && now < b.Ids.Count ? $" · {now} now" : "");
                    var text = Text(label, BoldFont, 10.5, now > 0 && !ViewClock.Ended ? HereBrush : DimTextBrush, dpi);
                    if (b.Ids.Count == 1)
                    {
                        // One thread: its name, no menu (nothing to pick or split; its own box goes back with its ×).
                        Trim(text, Math.Max(20, b.Area.Width - 2 * TextPad));
                        dc.DrawText(text, new Point(cx + 4, cy + 1));
                        namesFrom = cx + 4 + text.Width;
                        goto chipDone;
                    }
                    Trim(text, Math.Max(20, b.Area.Width - 2 * TextPad - 8 - 14));
                    var menu = new Rect(cx, cy, text.Width + 8 + 14, IdsHeight - 2);
                    dc.DrawRoundedRectangle(picked ? ChipSelectedFill : ChipFill, picked ? ChipSelectedPen : ChipPen, menu, 3, 3);
                    var textAt = new Point(cx + 4, cy + 1);
                    dc.DrawText(text, textAt);
                    AppIcon.Draw(dc, "Expand", new Point(menu.Right - 15, cy + (menu.Height - 11) / 2), 11, DimTextBrush);
                    var underlined = now > 0 && !ViewClock.Ended ? HereBrush : DimTextBrush;
                    _hot.Add((() => boxNow == _hoverMenu, d => Underline(d, text, textAt, underlined)));
                    _menus.Add((menu, b));
                    namesFrom = menu.Right;
                chipDone:;
                }
                if (b.Rows.Count > 0 && !double.IsNaN(namesFrom))
                    DrawColumnNames(dc, b, namesFrom, cy + 1, dpi);

                if (b.Note != null)
                {
                    var note = Text(b.Note, Font, 11.5, DimTextBrush, dpi);
                    note.SetFontStyle(FontStyles.Italic);
                    Trim(note, b.Area.Width - 2 * TextPad);
                    dc.DrawText(note, new Point(b.Area.X + TextPad, FramesTop(b)));
                }
                DrawPart("box: header, frame");
                if (b.Scrolls)
                    dc.PushClip(new RectangleGeometry(RowsArea(b))); // its rows, scrolled: what is out of its rows' area cut
                if (b.ScrollsX)
                    dc.PushClip(new RectangleGeometry(TreeArea(b))); // scrolled sideways: the lines only right of the loop arrows
                if (_linesAtToggles)
                    DrawCallLines(dc, b); // under the [+] boxes
                if (b.ScrollsX)
                    dc.Pop();
                DrawPart("box: call lines");
                // Scrolled sideways: one clip for its rows' names (a geometry per row: the whole page's picture with Godot's
                // 155,000 rows drawn did not finish in a minute).
                RectangleGeometry? treeClip = null;
                if (b.ScrollsX)
                {
                    treeClip = new RectangleGeometry(TreeArea(b));
                    treeClip.Freeze();
                }
                // The rows: the frames, the deepest at the top, each with the OS calls it makes above it;
                // where threads are now, their wait at the right.
                var (firstDrawn, lastDrawn) = DrawnRows(b);
                for (int row = firstDrawn; row <= lastDrawn; row++)
                {
                    var (index, leaf) = b.Rows[row];
                    var f = leaf?.Node ?? b.Frames[index];
                    double y = RowTop(b, row);
                    if (y + RowHeight < _drawnTop || y > _drawnBottom || b.Scrolls && !DrawAll && (y + RowHeight <= FramesTop(b) || y >= RowsBottom(b)))
                    {
                        // Not near the window: not drawn (nor its menu, chips, toggles: only what is drawn is hovered and
                        // clicked).
                        continue;
                    }
                    Brush? rowFill = null;
                    if (_search.Length > 0 && RowMatches(b, index, leaf))
                    {
                        bool now = _matchAt < _matches.Count && _matches[_matchAt].Box == b && _matches[_matchAt].Row == row;
                        rowFill = now ? SearchNowFill : SearchFill;
                        dc.DrawRectangle(rowFill, now ? SearchNowPen : null, new Rect(b.Area.X + 1.5, y + 0.5, b.Area.Width - 3, RowHeight - 1));
                    }
                    if (_flash is Flash flash && flash.Box.Key == b.Key && RowNodes(b, index, leaf).Any(x => x.Id == flash.Node.Id))
                    {
                        dc.DrawRectangle(flash.Fill, null, new Rect(b.Area.X + 1.5, y + 0.5, b.Area.Width - 3, RowHeight - 1));
                        rowFill = flash.Fill;
                        flash.Drawn = true;
                    }
                    // No bar at the row's left for the frames on the stacks now (the box got too
                    // noisy to watch with the replay; where threads are, the wait at the right tells).
                    var threadsHere = leaf?.Threads ?? b.EndingAt[index];
                    if (row < b.Inside.Length && b.Inside[row].Count > 0) // threads in calls hidden in it
                        threadsHere = threadsHere.Concat(b.Inside[row]).Distinct().ToList();
                    bool here = threadsHere.Count > 0;
                    double nest = row < b.Nest.Length ? b.Nest[row] * OpenIndent : 0;
                    double tx = b.Area.X + b.Indent - b.ScrollX + b.Gutter + TextPad + 12 + b.ToggleRoom + nest;
                    // Scrolled sideways: its name, [+], chips cut at the part that scrolls (the counts drawn after them, not cut).
                    // A row out of its rows' area (drawn for the whole page's picture): cut by that already.
                    bool clipRow = treeClip != null && y + RowHeight > FramesTop(b) && y < RowsBottom(b);
                    if (clipRow)
                        dc.PushClip(treeClip);
                    if (row < b.Toggle.Length && b.Toggle[row] != 0)
                    {
                        // > folded, v open (it was [+] and [−]). On the row's fill: the call lines end under it.
                        var square = new Rect(tx - b.ToggleRoom, y + (RowHeight - 9) / 2, 9, 9);
                        var under = square;
                        under.Inflate(1, 1);
                        // Under it the row's own fill (a search match, a flash), else the box's: the call lines end under the
                        // glyph, no light square around it on a marked row.
                        dc.DrawRectangle(rowFill ?? BoxFill, null, under);
                        DrawRowChevron(dc, square, b.Toggle[row] != 1, TogglePen);
                        _toggles.Add((InTree(b, new Rect(square.X - 3, y, b.ToggleRoom + 2, RowHeight)), b.ToggleKey[row]));
                    }
                    // No yellow marker where threads are (too noisy); the wait at the right tells.
                    var more = row < b.MoreCount.Length && b.MoreCount[row] > 0 ? RowText(MoreText(b, row), Font, 11, DimTextBrush, dpi) : ((Drawing Drawing, double Width)?)null;
                    var rowLinks = RowLinks(b, index, leaf);
                    double chipsWidth = RowChipsWidth(b, row, dpi);
                    double room = b.Area.Width + b.ExtraX - (b.Scrolls ? BarRoom : 0) - b.Indent - b.Gutter - b.ToggleRoom - nest - 2 * TextPad - 12 - CountColumns - (more?.Width ?? 0) - chipsWidth;
                    // Its call count (as in the call tree), right-aligned in its column.
                    var counted = Counted(b, f); // a thread picked: its own calls (null: it made none here)
                    double agoMs = counted?.LastAgoMs ?? double.NaN;
                    long merged = row < b.MergedRows.Length && b.MergedRows[row] is List<int> mergedRows && b.AllRows != null
                        ? mergedRows.Sum(x => b.AllRows[x].Leaf is Leaf ml ? CountsOf(b, ml.Node)?.Count ?? 0 : 0) : 0;
                    bool os = f.Os != OsKind.None, library = f.IsLibrary && !os;
                    // An OS call not made for a minute: grey. Not an own function: its name always black (opened rows of calls made
                    // a while ago, the reading of a configuration, the connect, turned grey and looked like library calls; work
                    // PC).
                    bool lately = leaf == null || !os || (DateTime.Now - leaf.LastSeen).TotalSeconds < GreySeconds;
                    // A call with a box of its own (the row menu's "own box"): marked in its kind's box.
                    var ownNode = leaf == null || leaf.More > 0 || b.OwnFrom != null ? null : leaf.Chain.Count > 0 ? leaf.Chain[0] : leaf.Node;
                    bool hasOwn = ownNode != null && _ownBoxes.Count > 0 && _ownBoxes.Any(o => o.Kind == b.Kind && o.Key == ownNode.Key);
                    string label = RowLabel(b, index, leaf) + (hasOwn ? " · own box" : "");
                    // The anonymized names ("F4: ") quieter than the name: grey, not bold.
                    string aliases = RowAliases(b, index, leaf);
                    var name = RowText(label, here || !library && !os ? NameBoldFont : NameFont, NameSize,
                        here && threadsHere.Any(t => t.Status.Stuck) ? StuckBrush : !lately ? DimTextBrush : os ? OsBrush : library ? DimTextBrush : TextBrush, dpi,
                        Math.Max(20, room), aliases.Length > 0 ? aliases.Length + 2 : 0);
                    DrawRowText(dc, name.Drawing, tx, y);
                    // What follows the name (its link chips, the row menu) at the bold name's end: an OS call or library row
                    // turns bold while threads are in it, and its chips moved right and back.
                    double nameRoom = here || !library && !os ? name.Width : RowText(label, NameBoldFont, NameSize, TextBrush, dpi, Math.Max(20, room)).Width;
                    // A function with its source: a click opens it (underlined under the mouse).
                    // An OS call (no source of its own): the function that makes it.
                    var openable = leaf == null ? f : leaf.More > 0 ? null : leaf.Chain.Count > 0 ? leaf.Chain[0]
                        : leaf.Node.Os != OsKind.None ? b.Frames[index] : leaf.Node;
                    // The row's menu under the mouse (for the click on the name that opened the source): hide the
                    // function everywhere, a box of its own for this call, its source.
                    var menuNode = leaf == null ? f : leaf.More > 0 ? null : leaf.Chain.Count > 0 ? leaf.Chain[0] : leaf.Node;
                    if (menuNode != null && !menuNode.NoFunction && menuNode.Function.Length > 0)
                    {
                        var rowArea = new Rect(b.Area.X + 1, y, b.Area.Width - 2, RowHeight);
                        bool source = openable != null && openable.Os == OsKind.None && !string.IsNullOrEmpty(openable.SourceFile);
                        bool own = leaf != null && b.Tree && menuNode.Os == OsKind.None && menuNode.Calls.Count > 0;
                        // Right after the row's name and its link chips (not over them; at the row's right end it was too far).
                        string? toggleKey = row < b.Toggle.Length && b.Toggle[row] != 0 ? b.ToggleKey[row] : null;
                        // Made when it is needed (the row under the mouse, a click, a test), not for every row at every draw:
                        // its items' texts measured and, for an open row, all the box's rows looked through for each row
                        // (ShownBelow): with the numbers redrawn every second or two, a large page's draws took longer than
                        // that and the window stopped answering (Godot, .NET 10 viewer).
                        double menuLeft = tx + nameRoom + (more?.Width ?? 0) + 6 + chipsWidth + (chipsWidth > 0 ? -2 : 2);
                        if (b.ScrollsX) // scrolled sideways: where the part that scrolls shows it
                            menuLeft = Math.Max(TreeArea(b).Left + 4, Math.Min(menuLeft, TreeRight(b)));
                        var box = b;
                        var menu = new Lazy<List<(Rect Area, string Text, int Action)>>(() => RowMenu(rowArea, menuLeft, source, own, toggleKey, box, dpi));
                        // The rows on the page (a click selects, the right button its menu); no menu under the mouse any
                        // more: its commands in the workspace's toolbar and the row's menu.
                        _rowMenus.Add((rowArea, menuNode, source ? openable : null, b, menu, toggleKey, name.Drawing, tx, name.Width));
                    }
                    if (more != null) // how many rows its collapsed calls have
                        DrawRowText(dc, more.Value.Drawing, tx + nameRoom, y + 1);
                    // Its links to other threads: a chip each, a click goes to the other end.
                    double chipX = tx + nameRoom + (more?.Width ?? 0) + 6;
                    if (CutOff(b, index, leaf))
                    {
                        var t = Text(DeeperText, Font, 10.5, LinksInBrush, dpi);
                        var area = new Rect(chipX, y + 3, t.Width + 10, RowHeight - 6);
                        dc.DrawRoundedRectangle(LinkChipFill, LinkChipPen, area, 3, 3);
                        dc.DrawText(t, new Point(area.X + 5, area.Y + (area.Height - t.Height) / 2));
                        _deeperChips.Add(InTree(b, area));
                        chipX = area.Right + 8;
                    }
                    if (row < b.LinksIn.Length && b.LinksIn[row] > 0) // links in what it hides: a click opens them
                    {
                        var t = Text(b.LinksIn[row].ToString(), Font, 10.5, LinksInBrush, dpi);
                        var area = new Rect(chipX, y + 3, t.Width + 10 + LinksInIcon, RowHeight - 6);
                        dc.DrawRoundedRectangle(LinkChipFill, null, area, 3, 3);
                        AppIcon.Draw(dc, "Links", new Point(area.X + 4, area.Y + (area.Height - 12) / 2), 12, LinksInBrush);
                        dc.DrawText(t, new Point(area.X + 5 + LinksInIcon, area.Y + (area.Height - t.Height) / 2));
                        _linksInChips.Add((InTree(b, area), b));
                        chipX = area.Right + 8;
                    }
                    foreach (var c in rowLinks)
                    {
                        var t = Text(ChipText(c), BoldFont, 10, TextBrush, dpi);
                        var area = new Rect(chipX, y + 2, t.Width + 12, RowHeight - 4);
                        dc.DrawRoundedRectangle(LinkChipFill, LinkChipPen, area, 4, 4);
                        dc.DrawText(t, new Point(area.X + 6, area.Y + (area.Height - t.Height) / 2));
                        _linkChips.Add((InTree(b, area), c.TargetKind, c.Target));
                        chipX = area.Right + 4;
                    }
                    if (clipRow)
                        dc.Pop();
                    // Its own calls and those made below it, each blue while there are any (in the last seconds). Below: a function
                    // that runs for long (called once, long ago) shows that something in it is active; followed row by row to
                    // what is.
                    var shown = CountsOf(b, f);
                    long selfCalls = (shown?.Count ?? 0) + merged, childCalls = leaf?.More > 0 ? 0 : shown?.CallsBelow ?? 0;
                    double selfRight = RowsRight(b) - TextPad - _rightRoom - WaitGap;
                    void DrawCount(long n, double lastMs, double right)
                    {
                        if (n == 0)
                            return;
                        bool now = !ViewClock.Ended && lastMs < ActiveSeconds * 1000; // (not when NaN)
                        var count = RowText(CountText(n), Font, 11, now ? ActiveBrush : DimTextBrush, dpi, number: true);
                        DrawRowText(dc, count.Drawing, right - count.Width, y + 1);
                    }
                    DrawCount(selfCalls, agoMs, selfRight);
                    DrawCount(childCalls, counted?.BelowAgoMs ?? double.NaN, selfRight - _countRoom - WaitGap);
                    if (!here && !double.IsNaN(agoMs))
                    {
                        var ago = RowText(AgoTexts.Of(agoMs), Font, 11, DimTextBrush, dpi, number: true);
                        DrawRowText(dc, ago.Drawing, RowsRight(b) - TextPad - ago.Width, y + 1);
                    }
                    if (here)
                    {
                        // In its slot: ⏳ at the slot's start, the time right-aligned, so neither moves
                        // when the time gets longer or shorter.
                        var brush = threadsHere.Any(t => t.Status.Stuck) ? StuckBrush
                            : threadsHere.Any(t => t.Status.Overdue || t.Status.SlowCall) ? OverdueBrush : DimTextBrush;
                        string text = WaitText(threadsHere);
                        double slot = _rightRoom, start = RowsRight(b) - TextPad - slot;
                        if (text.StartsWith("⏳", StringComparison.Ordinal))
                        {
                            dc.DrawText(Text("⏳", Font, 11, brush, dpi), new Point(start, y + 1));
                            text = text.Substring(1).Trim();
                        }
                        var wait = Text(text, Font, 11, brush, dpi);
                        dc.DrawText(wait, new Point(RowsRight(b) - TextPad - wait.Width, y + 1));
                    }
                }
                DrawPart("box: rows");
                if (!_linesAtToggles)
                {
                    if (b.ScrollsX)
                        dc.PushClip(new RectangleGeometry(TreeArea(b)));
                    DrawCallLines(dc, b);
                    if (b.ScrollsX)
                        dc.Pop();
                }
                // Below the frames: its threads outside the recorded code now (in the library that calls
                // its callbacks, or idle in the thread pool).
                if (b.Outside != null)
                {
                    double y = FramesTop(b) + b.Rows.Count * RowHeight - b.ScrollY;
                    var outside = Text(OutsideOf(b.Outside), Font, 11.5, DimTextBrush, dpi);
                    outside.SetFontStyle(FontStyles.Italic);
                    Trim(outside, Math.Max(20, b.Area.Width - b.Indent - 2 * TextPad - 12));
                    dc.DrawText(outside, new Point(b.Area.X + b.Indent + TextPad + 12, y));
                }
                if (b.Scrolls)
                    dc.Pop();
                // A card: where its threads are now, a line each ("8 in mysql_insert › srw_mutex::wait   ⏳ 40 ms").
                double belowRows = BelowRows(b);
                foreach (var line in b.NowLines)
                {
                    var right = Text(line.Right, Font, 11, line.State == 2 ? StuckBrush : line.State == 1 ? OverdueBrush : DimTextBrush, dpi);
                    var text = Text(line.Text, Font, 11.5, line.State == 2 ? StuckBrush : TextBrush, dpi);
                    Trim(text, Math.Max(20, b.Area.Width - 2 * TextPad - 16 - right.Width));
                    dc.DrawText(text, new Point(b.Area.X + TextPad + 4, belowRows + 1));
                    dc.DrawText(right, new Point(b.Area.Right - TextPad - right.Width, belowRows + 1));
                    belowRows += RowHeight;
                }
                // Its chips below: its tree (a card's "▸ 30 boxes", shown "▾ fold 30 boxes"), its idle boxes left out.
                if (HasChips(b) && !b.PathStub)
                {
                    double chipX = b.Area.X + TextPad, chipY = belowRows + 1;
                    void Chip(string label, List<(Rect, string)> into)
                    {
                        var t = Text(label, Font, 10.5, LinksInBrush, dpi);
                        var chipArea = new Rect(chipX, chipY, t.Width + 10, IdsHeight - 3);
                        dc.DrawRoundedRectangle(LinkChipFill, LinkChipPen, chipArea, 3, 3);
                        dc.DrawText(t, new Point(chipArea.X + 5, chipArea.Y + (chipArea.Height - t.Height) / 2));
                        into.Add((chipArea, b.Key));
                        chipX = chipArea.Right + 6;
                    }
                    if (b.CardBelow > 0)
                        Chip($"▸ {b.CardBelow} box{(b.CardBelow == 1 ? "" : "es")}", _cardChips);
                    else if (b.Root == b && b.TreeBoxes >= CardBoxes && !ShowIdle)
                        Chip($"▾ fold {b.TreeBoxes} boxes", _cardChips);
                    if (b.IdleCount > 0 && !ShowIdle)
                        Chip((_idleOpen.Contains(b.Key) ? $"▾ hide {b.IdleCount} idle box{(b.IdleCount == 1 ? "" : "es")}" : $"▸ {b.IdleCount} idle box{(b.IdleCount == 1 ? "" : "es")}") +
                            (b.IdleThreads > 0 ? $" · {b.IdleThreads} waiting" : ""), _idleChips);
                }
                // The loop arrows: from the last row of the repeated calls back down to the first, the
                // repetitions left of it (×10, ×8–12); nested loops side by side. A loop of one row (a
                // Sleep repeated until something is ready): an arrow over the row's height.
                // The outer ones left: each its repetitions, then its arrow. An inner loop on the same
                // rows as an outer one is drawn a little smaller, inside it.
                DrawPart("box: below the rows");
                b.LoopAt.Clear();
                if (b.Scrolls)
                    dc.PushClip(new RectangleGeometry(RowsArea(b))); // the loop arrows with the rows
                if (b.LoopInside == null || b.LoopInsideVersion != _replayVersion || b.LoopInside.Length != b.Loops.Count)
                {
                    // How many outer loops each is inside of (for the layout: loops x loops, not at every draw).
                    b.LoopInside = new int[b.Loops.Count];
                    for (int l = 0; l < b.Loops.Count; l++)
                        for (int o = 0; o < l; o++)
                            if (b.Loops[o].First <= b.Loops[l].First && b.Loops[o].Last >= b.Loops[l].Last)
                                b.LoopInside[l]++;
                    b.LoopInsideVersion = _replayVersion;
                }
                for (int l = 0; l < b.Loops.Count; l++)
                {
                    var (first, last, label, _) = b.Loops[l];
                    // Its column (Layout); the arrow at the column's right, its label right-aligned before it.
                    int column = l < b.LoopColumn.Length ? b.LoopColumn[l] : 0;
                    double columnRight = b.Area.X + 4 + (column + 1 < b.ColumnAt.Length ? b.ColumnAt[column + 1] : b.LoopLabels) - 5;
                    double x = columnRight, labelRight = x - 3, right = b.Area.X + b.Indent + 4;
                    // How many outer loops it is inside of: that much smaller.
                    int inside = b.LoopInside[l];
                    double top, bottom;
                    if (first == last)
                    {
                        double inset = 3 + Math.Min(2 * inside, 3);
                        top = RowTop(b, first) + inset;
                        bottom = RowTop(b, last) + RowHeight - inset;
                    }
                    else
                    {
                        double a = RowTop(b, first), z = RowTop(b, last);
                        top = Math.Min(a, z) + RowHeight / 2 + 2 * inside;
                        bottom = Math.Max(a, z) + RowHeight / 2 - 2 * inside;
                    }
                    b.LoopAt.Add((x, right, top, bottom)); // every loop's (the replay finds them by number)
                    if (bottom + RowHeight < _drawnTop || top - RowHeight > _drawnBottom)
                        continue; // not near the window: not drawn
                    var count = Text(b.ShortLoops ? ShortLoopLabel(label) : label, Font, 9.5, LoopBrush, dpi);
                    // Back to the loop's first call: the lowest row as a stack grows, the top one from top to bottom.
                    double back = s_topDown ? top : bottom, on = s_topDown ? bottom : top;
                    dc.DrawLine(LoopPen, new Point(right, on), new Point(x, on));
                    dc.DrawLine(LoopPen, new Point(x, top), new Point(x, bottom));
                    dc.DrawLine(LoopPen, new Point(x, back), new Point(right - 1, back));
                    DrawHead(dc, LoopBrush, new Point(x, back), new Point(right, back));
                    dc.DrawText(count, new Point(labelRight - count.Width, (top + bottom - count.Height) / 2));
                }
                if (b.Scrolls)
                    dc.Pop();
                dc.DrawRoundedRectangle(null, stuck ? StuckPen : overdue ? OverduePen : BoxPen, b.Area, 3, 3);
                // Grey: a veil of the page's colour over it (1 - Faded), the same as drawing it at Faded opacity on the
                // page. Not PushOpacity: in software (Remote Desktop) every opacity group is drawn into a surface of
                // its own at each frame; after a long load most boxes are grey: scrolling at 14 frames/s, 32 so.
                if (faded)
                {
                    var veil = Veil();
                    var area = b.Area;
                    area.Inflate(1.5, 1.5); // over its frame's line too
                    dc.DrawRoundedRectangle(veil, null, area, 4, 4);
                }
                }
                finally
                {
                    DrawPart("box: after the rows");
                    boxContext.Close();
                    dc = page;
                    DrawPart("box: closed");
                }
            }

            // No arrows between boxes (with the rows scrolled in their boxes they pointed to the boxes'
            // edges): a thread waiting for a lock held by another says so in its row ("lock held by ...").
        }

        const string OutsideText = "between calls: in code without Thread::Insight";
        // A thread whose stack went with its lost events (its ring overflowed; LevelDB's busy threads,
        // shown as "in code without hooks" although they were in hooked code, much of it muted).
        const string LostPlaceText = "place not known: its events were lost";
        static string OutsideOf(List<ThreadNow>? threads)
        {
            int lost = threads?.Count(t => t.Status.EventsLost) ?? 0;
            return lost == 0 ? OutsideText : lost == threads!.Count ? LostPlaceText : $"{OutsideText}; of them {lost}: {LostPlaceText}";
        }
        ulong _lostEvents; // events the rings lost so far (for the anonymized text)
        string _mutedText = "";
        string _behindText = "";
        IReadOnlyDictionary<string, ulong> _lostByKind = new Dictionary<string, ulong>();
        // What a box's header says of its threads' events lost ("": none).
        string LostText(Box b) => b.Tree && b.Original == null && _lostByKind.TryGetValue(b.Kind, out ulong lost) && lost > 0 ? $"{lost:N0} events lost" : "";
        string _updateText = "";
        double _showMs, _maxShowMs; // the page built from an update (on the UI thread): the last time, the longest
        string _showParts = "";
        int _builds, _folds;
        string? _startNote;
        IReadOnlyList<(string Function, bool Library, bool Os, ulong Events)> _topEvents = Array.Empty<(string, bool, bool, ulong)>();
        ulong _lostAtStart; // ... by LostStartSeconds after the first update
        DateTime _firstShow = DateTime.MinValue;
        readonly Queue<(DateTime At, ulong Lost)> _lostSamples = new Queue<(DateTime, ulong)>();
        const double LostStartSeconds = 30, LostRecentSeconds = 60;

        // "×10", "×3–78": how often a loop's calls repeated in one call.
        // "+": more often than that (only the first calls of a long call are kept in order).
        // A scrolling box's loop label with its large counts shortened ("×1–63893+" -> "×1–64k+"): Godot's main box had a
        // loop strip of 160 px from labels like that, its rows far right (the tree more to the left).
        static string ShortLoopLabel(string label) =>
            System.Text.RegularExpressions.Regex.Replace(label, @"\d{5,}", m =>
            {
                double n = double.Parse(m.Value, CultureInfo.InvariantCulture);
                return n >= 1e6 ? (n / 1e6).ToString(n >= 1e7 ? "0" : "0.#", CultureInfo.InvariantCulture) + "M"
                    : (n / 1e3).ToString("0", CultureInfo.InvariantCulture) + "k";
            });
        static string LoopLabel(CallTreeNode n) => (n.LoopMin == n.LoopMax ? $"×{n.LoopMax}" : $"×{n.LoopMin}–{n.LoopMax}") + (n.LoopCut ? "+" : "");
        const string LoaderKind = "module loader";
        const string StartingNote = "starting: the code before main";

        // An own call that is over in less than ShortCallMs on average (not known yet: not short).
        static bool IsShort(CallTreeNode n) => !n.IsLibrary && n.Os == OsKind.None && !double.IsNaN(n.AverageMs) && n.AverageMs < ShortCallMs;

        // A place is a path of the call tree's nodes, not of names: a library template's instances share a
        // name (asio's handler_work::complete for each handler), and their paths made one place with the
        // calls of one of them (a handler at 70 % of the calls showed "2 %"). The boxes still go by name.
        // "85 %", "< 1 %" (a call made once in a loop's thousand rounds is not 0 %).
        static string ShareText(double share) =>
            share < 0.01 ? "< 1 %" : Math.Min(100, share * 100).ToString("0", CultureInfo.InvariantCulture) + " %";

        static string PlaceKey(string kind, List<CallTreeNode> frames) => kind + "|" + string.Join("/", frames.Select(f => f.Id));

        // A call that has not returned yet (a thread's loop, an event loop's run): no call of it ended.
        static bool Running(CallTreeNode n) => n.Count > 0 && double.IsNaN(n.AverageMs) && !n.Returned;

        // The endpoints an OS call reads (recv, ReadFile, accept: In) or writes (send, WriteFile, connect).
        // Not select or GetQueuedCompletionStatus: they wait for data the reads then get (or that an
        // overlapped read started earlier, WSARecv, already asked for).
        static IReadOnlyList<(string Name, bool In)> IoList(CallTreeNode n)
        {
            bool input = n.Os == OsKind.Read || n.Os == OsKind.Accept, output = OsKinds.IsOutput(n.Os);
            return (input || output) && n.Endpoints.Count > 0 ? n.Endpoints.Select(e => (e, input)).ToArray() : Array.Empty<(string, bool)>(); // most rows: none, no list
        }

        // A thread is picked and this box is in its tree.
        bool Picked(Box b) => _only != 0 && b.Root != null && b.Root.Ids.Any(x => x.Id == _only);

        // ... and the thread was not in it.
        bool Dimmed(Box b) => Picked(b) && !b.Ids.Any(x => x.Id == _only);

        // No thread there and no call in it for GreySeconds: grey (until a thread or a call comes).
        static bool Idle(Box b) => b.Threads.Count == 0 && (DateTime.Now - b.LastSeen).TotalSeconds >= GreySeconds;

        // A call's node of this update (a box keeps the frames of when a thread was last there).
        CallTreeNode Current(Box b, CallTreeNode n) => b.OwnFrom != null && _ownNodes.TryGetValue(b.Key, out var own) ? (own.TryGetValue(n.Id, out var o) ? o : n)
            : _current.TryGetValue((b.Kind, n.Key), out var c) ? c : n;

        // Threads are there now or were in the last ActiveSeconds: its marker pulses.
        static bool Active(Box b) => b.Threads.Count > 0 || (DateTime.Now - b.LastSeen).TotalSeconds < ActiveSeconds;

        // Where the frames start: below the header (and the line of thread ids).
        static double FramesTop(Box b) => b.Area.Top + HeaderHeight + b.IdLines * IdsHeight + (b.IdLines > 0 ? 2 : 0) + 3;

        // "now 2 · Ø 3,4": threads there now and on average lately (their ids in the line below);
        // for a kind of one thread its id: "T 4711", "T 4711 · Ø 0,7" where it is only now and then.
        string Header(Box b)
        {
            if (b.Original != null || b.PathStub)
                return b.CopyTitle;
            string average = b.Average.ToString("0.0", CultureInfo.CurrentCulture);
            if (b.Unseen)
                return ViewText.Short(b.Kind); // "T 4711", "module loader", "main" before it runs
            // The workspace's box: named as its thread box above it (the thread's entry function). No count of its threads:
            // the ids below the header and the Threads view tell them.
            if (b.Tree && b.OwnFrom != null && b.Frames.Count > 0)
                return $"{FrameName(b.Frames[0])}  ·  in {ViewText.Short(b.OwnThread != 0 ? ThreadCallTree.SplitName(b.Kind, b.OwnThread) : b.Kind)}";
            if (b.Tree)
                return ViewText.Short(b.Kind);
            return $"now {b.Threads.Count} · Ø {average}";
        }

        static string FrameName(CallTreeNode f) => (f.Os != OsKind.None ? f.Function : ViewText.Short(f.Function)) + (f.Unrecorded ? "  · not recorded" : "");

        // How long the threads at a box's top have been there: "⏳ 1.2 s", "⏳ 0.1–3.4 s", "running 0.6 s".
        static string WaitText(List<ThreadNow> threads)
        {
            var now = ViewClock.Now;
            var waits = threads.Where(t => t.Status.WaitingNode != 0 && t.Status.WaitingSince != null)
                .Select(t => Math.Max(0, (now - t.Status.WaitingSince!.Value).TotalMilliseconds)).OrderBy(ms => ms).ToList();
            if (waits.Count > 0)
            {
                string low = Elapsed(waits[0]), high = Elapsed(waits[waits.Count - 1]);
                if (low == high)
                    return "⏳ " + high;
                // "124–247 ms" when both are in the same unit.
                int space = low.LastIndexOf(' ');
                return "⏳ " + (space > 0 && high.EndsWith(low.Substring(space), StringComparison.Ordinal) ? low.Substring(0, space) : low) + "–" + high;
            }
            var running = threads.Where(t => t.Status.LongCall != 0).Select(t => t.Status.LongCallMs).DefaultIfEmpty(double.NaN).Max();
            return double.IsNaN(running) ? (threads.Any(t => t.Status.WaitingNode != 0) ? "⏳" : "running") : "running " + Elapsed(running);
        }

        // The widest the wait text gets (one thread, or a range for several): the same every update.
        static double WaitRoom(bool range, double dpi)
        {
            var samples = new List<string> { "⏳ 999 ms", "⏳ 9,9 s", "⏳ 999 s", "running 9,9 s", "running 999 s" };
            if (range)
                samples.AddRange(new[] { "⏳ 999–999 ms", "⏳ 999 ms–9,9 s", "⏳ 9,9–9,9 s", "⏳ 9,9–999 s" });
            return samples.Max(s => Text(s, Font, 11, TextBrush, dpi).Width);
        }

        static string Elapsed(double ms) =>
            ms >= 10_000 ? (ms / 1000).ToString("0", CultureInfo.CurrentCulture) + " s" :
            ms >= 1000 ? (ms / 1000).ToString("0.0", CultureInfo.CurrentCulture) + " s" :
            ms.ToString("0", CultureInfo.CurrentCulture) + " ms";

        static void DrawHead(DrawingContext dc, Brush brush, Point from, Point to)
        {
            var d = to - from;
            if (d.Length < 1)
                return;
            d.Normalize();
            var n = new Vector(-d.Y, d.X);
            var figure = new PathFigure { StartPoint = to, IsClosed = true, IsFilled = true };
            figure.Segments.Add(new LineSegment(to - d * 8 + n * 4, false));
            figure.Segments.Add(new LineSegment(to - d * 8 - n * 4, false));
            dc.DrawGeometry(brush, null, new PathGeometry(new[] { figure }));
        }

        Box? BoxAt(Point p) => _boxes.FirstOrDefault(b => !b.Hidden && b.Area.Contains(p));

        Group? GroupAt(Point p) => _groups.SelectMany(g => new[] { g }.Concat(_collapsed.Contains(g.Key) ? Enumerable.Empty<Group>() : g.Children))
            .FirstOrDefault(g => g.Header.Contains(p));

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_resize is Resize resize)
            {
                // Its new size as an outline; laid out when the button is released (a page's layout takes seconds).
                _resizeOutline = Outline(resize, e.GetPosition(this));
                DrawHover();
                return;
            }
            var at = e.GetPosition(this);
            if (_move is Move move)
            {
                var start = move.Box.Area;
                move.Outline = new Rect(Math.Max(0, start.X + at.X - move.From.X), Math.Max(0, start.Y + at.Y - move.From.Y), start.Width, start.Height);
                move.Slot = SlotAt(at, move.Root);
                DrawHover();
                return;
            }
            // Pressed on a box's header and dragged: the box moved; its outline goes with the mouse.
            if (_downArmed && e.LeftButton == MouseButtonState.Pressed && (Math.Abs(at.X - _downAt.X) > 5 || Math.Abs(at.Y - _downAt.Y) > 5)
                && BoxAt(_downAt) is Box pressed && _downAt.Y < pressed.Area.Top + HeaderHeight && !pressed.Hidden)
            {
                _downArmed = false; // no click on the release
                HideMenu();
                _toolTip.IsOpen = false;
                var pressedRoot = _roots.FirstOrDefault(r => Subtree(r).Contains(pressed)) ?? pressed;
                _move = new Move { Box = pressed, Root = pressedRoot, From = _downAt, Outline = pressed.Area };
                CaptureMouse();
                Cursor = Cursors.SizeAll;
                return;
            }
            HoverBox(BoxAt(at)?.Kind);
            Hover(at);
        }

        // A box resized with the mouse: its right edge, its bottom edge, the corner. Kept by box key, as
        // its scroll; a double-click on the edge gives it its own size again. Width: without its scroll bar's room; height:
        // the height its rows are shown in.
        readonly Dictionary<string, (double? Width, double? Rows)> _boxSize = new Dictionary<string, (double?, double?)>(StringComparer.Ordinal);
        sealed class Resize
        {
            public Box Box = null!;
            public int Mode;          // 1 its width, 2 its height, 3 both
            public Point From;
            public Size Start;
            public double MinHeight;
        }
        Resize? _resize;
        Rect? _resizeOutline;

        // A box moved with the mouse by its header: it goes into the rows where it is
        // dropped, between two boxes, and the others make room: no box over another. The order of the picked kinds changes
        // (the workspace lays them out in it); the boxes after it are laid out in rows again.
        sealed class Move
        {
            public Box Box = null!, Root = null!;
            public Point From;
            public Rect Outline;
            public Slot? Slot;
        }
        sealed class Slot
        {
            public int Row;          // the row it goes in (one past the last: a new row)
            public Box? Before;      // the box it goes in before; null: at the row's end
            public Box? After;       // the box it goes in after (at the row's end: its last box)
            public bool NewRow;      // a row of its own, before row Row (Before: that row's first box; null: after the last row)
            public Rect Marker;      // the bar in the gap: up and down, or across between rows (its height 0)
        }
        Move? _move;
        readonly HashSet<string> _dropped = new HashSet<string>(StringComparer.Ordinal); // the boxes there were when one was put in a row by the mouse (fitted: they keep their rows)

        // Where a box dropped at p goes in. In a row (not near its top or bottom): before the first box of it whose middle is
        // right of p. In the gap between two rows, or near their edges, above the first or below the last, or below a box lower
        // than its row: a row of its own there. A row is as high as its other boxes: the moved one leaves it (a high box could
        // not go below the low one beside it, its own height kept it in the row). The moved box is drawn where it is until it
        // is dropped: a bar in the gaps beside it, not over it. A place that leaves it where it is: none.
        Slot? SlotAt(Point p, Box moving)
        {
            const double edge = 12;
            var rows = _roots.Where(r => r.Original == null && !r.Hidden && _rowOf.ContainsKey(r.Key))
                .Select(r => (Root: r, Row: _rowOf[r.Key], Area: Subtree(r).Where(s => !s.Hidden).Select(s => s.Area).Aggregate(Rect.Union)))
                .GroupBy(r => r.Row).OrderBy(g => g.Key).ToList();
            if (rows.Count == 0)
                return null;
            double right = rows.Max(g => g.Max(r => r.Area.Right));
            bool Alone(int i) => i >= 0 && i < rows.Count && rows[i].All(r => r.Root == moving);
            Box FirstOf(IEnumerable<(Box Root, int Row, Rect Area)> row) =>
                row.Where(r => r.Root != moving).OrderBy(r => Seq(r.Root.Kind)).First().Root;
            // The bar between the other boxes of row i and the next row (its top; the last row: none).
            Rect Below(int i, double? next)
            {
                var others = rows[i].Where(r => r.Root != moving).ToList();
                double low = others.Max(r => r.Area.Bottom);
                var own = rows[i].FirstOrDefault(r => r.Root == moving);
                if (own.Root == null || own.Area.Bottom <= low)
                    return new Rect(Pad, next is double top ? (low + top) / 2 : low + BoxGap / 2, right - Pad, 0);
                // The moved box reaches further down: the bar beside it, on the mouse's side if a box is there.
                bool left = others.Any(r => r.Area.Left < own.Area.Left) && (p.X < own.Area.Left + own.Area.Width / 2 || !others.Any(r => r.Area.Left > own.Area.Left));
                return left ? new Rect(Pad, low + BoxGap / 2, own.Area.Left - BoxGap / 2 - Pad, 0)
                    : new Rect(own.Area.Right + BoxGap / 2, low + BoxGap / 2, right - own.Area.Right - BoxGap / 2, 0);
            }
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                double top = row.Min(r => r.Area.Top), bottom = row.Where(r => r.Root != moving || Alone(i)).Max(r => r.Area.Bottom);
                if (p.Y < top + edge)
                {
                    if (Alone(i) || Alone(i - 1))
                        return null; // a row of its own next to the one it is alone in: where it is
                    return new Slot { Row = row.Key, NewRow = true, Before = FirstOf(row), Marker = i == 0 ? new Rect(Pad, Math.Max(2, top - BoxGap / 2), right - Pad, 0) : Below(i - 1, top) };
                }
                var own = row.FirstOrDefault(r => r.Root == moving);
                if (own.Root != null && own.Area.Contains(p) && p.Y <= own.Area.Bottom - edge)
                    return null; // still over itself
                if (p.Y > bottom - edge || row.Any(r => p.X >= r.Area.Left && p.X <= r.Area.Right && p.Y > r.Area.Bottom - edge))
                    continue; // near its bottom, below it or below one of its boxes: the next row's top decides, or below the last row
                var inRow = row.OrderBy(r => r.Area.Left).ToList();
                int at = inRow.FindIndex(r => r.Area.Left + r.Area.Width / 2 > p.X);
                if (at < 0 ? inRow[inRow.Count - 1].Root == moving : inRow[at].Root == moving || at > 0 && inRow[at - 1].Root == moving)
                    return null; // beside itself: where it is
                double x = at < 0 ? inRow[inRow.Count - 1].Area.Right + BoxGap / 2 : at == 0 ? inRow[0].Area.Left - BoxGap / 2
                    : (inRow[at - 1].Area.Right + inRow[at].Area.Left) / 2;
                return new Slot
                {
                    Row = row.Key,
                    Before = at < 0 ? null : inRow[at].Root,
                    After = at < 0 ? inRow[inRow.Count - 1].Root : at > 0 ? inRow[at - 1].Root : null,
                    Marker = new Rect(Math.Max(1, x), top, 0, bottom - top),
                };
            }
            if (Alone(rows.Count - 1))
                return null;
            return new Slot { Row = rows[rows.Count - 1].Key + 1, NewRow = true, Marker = Below(rows.Count - 1, null) };
        }

        void EndMove(bool apply)
        {
            if (_move is not Move move)
                return;
            _move = null;
            if (IsMouseCaptured)
                ReleaseMouseCapture();
            Cursor = null;
            DrawHover();
            if (!apply || move.Slot is not Slot slot || (move.Outline.TopLeft - move.Box.Area.TopLeft).Length < 3)
                return;
            // The roots in the order they are laid out in, the moved one taken out and put in at its place.
            var order = _roots.Where(r => r.Original == null && r != move.Root)
                .OrderBy(r => Seq(r.Kind)).ToList();
            int at = slot.Before != null ? order.IndexOf(slot.Before) : slot.After != null ? order.IndexOf(slot.After) + 1 : order.Count;
            if (at < 0)
                return;
            order.Insert(at, move.Root);
            int seqNow = 0;
            foreach (var r in order)
                _pickSeq[r.Kind] = ++seqNow; // a thread's own box too: from now on in its place
            _pickCounter = Math.Max(_pickCounter, seqNow);
            if (slot.NewRow)
            {
                // A row of its own: the rows from there on one further down, as they were.
                foreach (var r in order.Skip(at + 1))
                    if (_rowOf.TryGetValue(r.Key, out int row) && row >= slot.Row)
                        _rowOf[r.Key] = row + 1;
            }
            else if (!FitWidth)
                foreach (var r in order.Skip(at + 1))
                    _rowOf.Remove(r.Key); // the ones after it: in rows again, where they fit
            _rowOf[move.Root.Key] = slot.Row;
            // Fitted: all boxes stay in their rows from now on, only where the bar was changes (one not dropped itself yet went up
            // to a row with room).
            _dropped.UnionWith(order.Select(r => r.Key));
            LayoutAgain();
        }
        /// <summary>A thread's box and its line in the thread list lit together: the same accent on both.
        /// </summary>
        public static Pen LinkedPen => Theme.Pen("Accent", 1.5);
        static Pen ResizePen => Theme.Cached("ParallelStacksView.ResizePen", () => Freeze(new Pen(Freeze(new SolidColorBrush(Theme.C(0x00, 0x78, 0xD4))), 1.5) { DashStyle = DashStyles.Dash }));

        // The edge of a box the mouse is on: its right edge (below its header: the × is there), its bottom edge, the corner.
        (Box Box, int Mode)? EdgeAt(Point p)
        {
            const double inside = 3, outside = 5;
            foreach (var b in _boxes)
            {
                if (b.Hidden || b.Rows.Count == 0 || b.Original != null || b.PathStub)
                    continue;
                var a = b.Area;
                bool right = p.X >= a.Right - inside && p.X <= a.Right + outside && p.Y >= a.Top + HeaderHeight && p.Y <= a.Bottom + outside;
                bool bottom = p.Y >= a.Bottom - inside && p.Y <= a.Bottom + outside && p.X >= a.Left && p.X <= a.Right + outside;
                if (right || bottom)
                    return (b, (right ? 1 : 0) | (bottom ? 2 : 0));
            }
            return null;
        }

        // The rows' height shown and the rest of a box (header, threads, a card's lines, its bars).
        static double RowsShown(Box b) => Math.Max(Math.Min(b.RowsHeight, b.RowsView), b.RowsRoom);

        static Resize StartResize(Box b, int mode, Point from) => new Resize
        {
            Box = b, Mode = mode, From = from, Start = b.Area.Size,
            MinHeight = b.Height - RowsShown(b) + Math.Min(b.RowsHeight, 3 * RowHeight),
        };

        // Its new size with the mouse at a point.
        static Rect Outline(Resize resize, Point at)
        {
            var b = resize.Box;
            double width = (resize.Mode & 1) != 0 ? Math.Max(MinBoxWidth, resize.Start.Width + at.X - resize.From.X) : resize.Start.Width;
            double height = (resize.Mode & 2) != 0 ? Math.Max(resize.MinHeight, resize.Start.Height + at.Y - resize.From.Y) : resize.Start.Height;
            return new Rect(b.Area.X, b.Area.Y, width, height);
        }

        /// <summary>For tests: a kind's box resized as by dragging its bottom right corner by (dx, dy).</summary>
        public string TestResizeBox(string kind, double dx, double dy)
        {
            var b = _boxes.FirstOrDefault(x => !x.Hidden && x.Original == null && x.Rows.Count > 0 && x.Kind.Contains(kind));
            if (b == null)
                return $"resize: no box of {kind}";
            var corner = new Point(b.Area.Right + 1, b.Area.Bottom + 1);
            if (EdgeAt(corner) is not { } edge || edge.Box != b || edge.Mode != 3)
                return $"resize: the corner of {b.Key} is not found as its corner";
            string key = b.Key, before = $"{b.Area.Width:0}x{b.Area.Height:0}";
            _resize = StartResize(b, 3, corner);
            _resizeOutline = Outline(_resize, new Point(corner.X + dx, corner.Y + dy));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            EndResize(true);
            double ms = clock.Elapsed.TotalMilliseconds;
            var now = _boxes.FirstOrDefault(x => x.Key == key);
            return now == null ? $"resize: {key} gone" : $"resized {kind}: {before} -> {now.Area.Width:0}x{now.Area.Height:0}, " +
                (now.Scrolls ? $"{now.RowsView / RowHeight:0} of {now.RowsHeight / RowHeight:0} rows shown" : "all rows shown") +
                (now.ScrollsX ? $", {now.ExtraX:0} px to scroll sideways" : ", not scrolled sideways") + $"; laid out in {ms:0} ms";
        }

        void EndResize(bool apply)
        {
            if (_resize is not Resize resize)
                return;
            _resize = null;
            var outline = _resizeOutline;
            _resizeOutline = null;
            if (IsMouseCaptured)
                ReleaseMouseCapture();
            DrawHover();
            if (!apply || outline is not Rect to)
                return;
            var b = resize.Box;
            _boxSize.TryGetValue(b.Key, out var size);
            if ((resize.Mode & 1) != 0)
                size.Width = Math.Round(to.Width - (b.Scrolls ? BarRoom : 0));
            if ((resize.Mode & 2) != 0)
                size.Rows = Math.Max(3 * RowHeight, to.Height - (b.Height - RowsShown(b)));
            _boxSize[b.Key] = size;
            LayoutAgain();
        }

        /// <summary>
        /// The boxes as wide as the workspace has room for (View > Fit workspace; with the threads and the
        /// I/O panel open the counts and the boxes' buttons were outside the window): all of one width as before, as many side
        /// by side as fit at their start width, that width shared among them; one alone may get narrower. A box resized with the
        /// mouse keeps its width while there is room for it. Off: all at the start width.
        /// </summary>
        public bool FitWidth
        {
            get => _fitWidth;
            set
            {
                if (_fitWidth == value)
                    return;
                _fitWidth = value;
                if (_boxes.Count > 0)
                    LayoutAgain();
            }
        }
        bool _fitWidth;
        double _fittedFor; // the room the boxes were laid out for

        // The room for boxes between the page's edges. The vertical bar's always kept free: the boxes' width would change
        // each time the bar comes or goes.
        double FitRoom() => Math.Max(MinFitWidth, (_scroller?.ActualWidth ?? 0) - SystemParameters.VerticalScrollBarWidth - 2 * Pad);
        const double MinFitWidth = 300, MaxFitWidth = 760;

        double FittedWidth()
        {
            if (_scroller == null || _scroller.ActualWidth <= 0)
                return StartWidth;
            double room = _fittedFor = FitRoom();
            int boxes = Math.Max(1, _roots.Count(r => r.Original == null));
            int side = Math.Max(1, Math.Min(boxes, (int)((room + BoxGap) / (StartWidth + BoxGap))));
            return Math.Floor(Math.Min(MaxFitWidth, (room - (side - 1) * BoxGap) / side));
        }

        void LayoutAgain()
        {
            Layout(sizesOnly: true); // a box resized: its rows as they are
            InvalidateMeasure();
            InvalidateVisual();
            Replay();
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            EndResize(false); // taken away (another window): as it was
            EndMove(false); // (its outline stayed, and the next click dropped the box)
        }

        // The wheel over a box whose rows scroll: its rows; at their end (or over another box) the page.
        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            var at = e.GetPosition(this);
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _boxes.LastOrDefault(b => !b.Hidden && b.ScrollsX && b.Area.Contains(at)) is Box wide)
            {
                // Shift and the wheel: its rows sideways.
                double toX = Math.Max(0, Math.Min(wide.ExtraX, wide.ScrollX - e.Delta / 120.0 * 3 * OpenIndent));
                if (toX != wide.ScrollX)
                {
                    ScrollBoxX(wide, toX);
                    e.Handled = true;
                    return;
                }
            }
            var box = _boxes.LastOrDefault(b => !b.Hidden && b.Scrolls && b.Area.Contains(at));
            if (box != null)
            {
                double to = Math.Max(0, Math.Min(MaxScroll(box), box.ScrollY - e.Delta / 120.0 * 3 * RowHeight));
                if (to != box.ScrollY)
                {
                    ScrollBox(box, to);
                    e.Handled = true;
                    return;
                }
            }
            base.OnMouseWheel(e);
        }

        /// <summary>For tests: the mouse at a point of the page (as a mouse move there), and the page's draws so far.</summary>
        public void HoverAt(Point p) => Hover(p);
        /// <summary>For tests: the time spent finding and drawing what the mouse is on, and how often (the scroll test).</summary>
        public double HoverMs { get; private set; }
        public long Hovers { get; private set; }
        public double HoverDrawMs { get; private set; }
        public long Renders => _renders;
        /// <summary>For tests: drawing left out, to find what a frame costs: 1 the page's own (lines, arrows,
        /// headers), 2 the boxes, 4 the layers over them.</summary>
        public int TestSkip { get; set; }
        /// <summary>The pulsing of the markers of threads there now: on only while the page follows a program that
        /// runs (else steady: nothing goes on there, and the window has nothing to draw).</summary>
        public void SetPulse(bool on)
        {
            if (on == _pulses)
                return;
            _pulses = on;
            // 10 frames a second: the page is one drawing, and each frame of the pulse has the render thread
            // draw all of it anew (at the default 60 a core was busy with it, and scrolling lagged).
            var pulse = new System.Windows.Media.Animation.DoubleAnimation(1, 0.2, TimeSpan.FromSeconds(1)) { AutoReverse = true, RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(pulse, 10);
            foreach (var brush in new Brush[] { _pulseFill, _pulsePen.Brush })
                brush.BeginAnimation(Brush.OpacityProperty, on ? pulse : null);
        }

        bool _pulses;

        void Hover(Point at)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                FindHover(at);
            }
            finally
            {
                Hovers++;
                HoverMs += (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            }
        }

        void FindHover(Point at)
        {
            // Over a box's scroll bar (a WPF child; its moves come here too): no row's menu, no tooltip.
            if (_bars.Values.Any(x => x.Area.Contains(at)))
            {
                HideMenu();
                _toolTip.IsOpen = false;
                _tip = null;
                Cursor = null;
                return;
            }
            // The shown menu first: below its row it lies over the next one, and keeps the row hovered, also in the
            // gaps between its items and to its row (there the next row took the hover, and the menu went before the click).
            var overRow = _rowMenus.FirstOrDefault(r => _menuRow is Rect h && r.Row == h && MenuBounds(r.Menu.Value, r.Row).Contains(at));
            if (overRow.Node == null)
                overRow = _rowMenus.FirstOrDefault(r => r.Row.Contains(at));
            // On a row's link chips (to the other boxes' calls): no row menu, the chip is what the mouse is after.
            // Not when its menu is shown: the chips lie between the name and the menu, on the way to it the
            // menu went (a large program); a click on a chip still goes to the chip.
            if (overRow.Node != null && !(_menuRow is Rect shown && overRow.Row == shown)
                && (_linkChips.Any(c => c.Area.Contains(at)) || _linksInChips.Any(c => c.Area.Contains(at))))
                overRow = default;
            Rect? hoverRow = overRow.Node != null ? overRow.Row : (Rect?)null;
            int hoverItem = overRow.Node != null && overRow.Row == _menuRow ? overRow.Menu.Value.FindIndex(m => m.Area.Contains(at)) : -1;
            if (hoverRow != _hoverRow || hoverItem != _hoverMenuItem)
            {
                _hoverRow = hoverRow; // lit (no menu any more: a click selects the row)
                _hoverMenuItem = hoverItem;
                DrawHover();
            }
            if (hoverItem >= 0)
            {
                Cursor = Cursors.Hand;
                return;
            }
            string? hoverClose = _closeButtons.FirstOrDefault(b => b.Area.Contains(at)).Box?.Key;
            if (hoverClose != _hoverClose)
            {
                _hoverClose = hoverClose;
                DrawHover();
            }
            string? hoverInit = _initButtons.FirstOrDefault(b => b.Area.Contains(at)).Module;
            if (hoverInit != _hoverInit)
            {
                _hoverInit = hoverInit;
                DrawHover();
            }
            var overName = _nameAreas.FirstOrDefault(a => a.Area.Contains(at));
            Rect? hoverName = overName.Node != null ? overName.Area : (Rect?)null;
            if (hoverName != _hoverName)
            {
                _hoverName = hoverName;
                DrawHover();
            }
            var p = at;
            var box = BoxAt(p);
            var menuBox = _menus.FirstOrDefault(m => m.Area.Contains(p)).Box;
            var group = GroupAt(p);
            var edge = OnShownMenu(p) ? null : EdgeAt(p); // the menu over a box's edge: no resize there (as the click)
            Cursor = edge is { } onEdge ? (onEdge.Mode == 3 ? Cursors.SizeNWSE : onEdge.Mode == 1 ? Cursors.SizeWE : Cursors.SizeNS) :
                _cardChips.Any(c => c.Area.Contains(p)) || menuBox != null || _idleRootChips.Any(c => c.Area.Contains(p)) || box != null && (box.Original != null || box.PathStub || p.Y < box.Area.Top + HeaderHeight) || _initButtons.Any(b => b.Area.Contains(p)) ||
                _linkChips.Any(c => c.Area.Contains(p)) || _linksInChips.Any(c => c.Area.Contains(p)) || _idleChips.Any(c => c.Area.Contains(p)) || _deeperChips.Any(c => c.Contains(p)) ? Cursors.Hand : null;
            if (group?.Key != _hoverGroup)
            {
                _hoverGroup = group?.Key; // underlined while the mouse is on it
                DrawHover();
            }
            if (menuBox != _hoverMenu)
            {
                _hoverMenu = menuBox; // underlined while the mouse is on it
                DrawHover();
            }
            if (menuBox != null)
            {
                _toolTip.IsOpen = false;
                _tip = null;
                return;
            }
            var ioButton = _ioButtons.FirstOrDefault(x => x.Area.Contains(p));
            if (ioButton.Box?.Key != _hoverIo)
            {
                _hoverIo = ioButton.Box?.Key;
                DrawHover();
            }
            if (ioButton.Box != null)
            {
                Cursor = Cursors.Hand;
                if (!Equals(_tip, ioButton.Box.Io) || !_toolTip.IsOpen)
                {
                    _tip = ioButton.Box.Io;
                    var names = ioButton.Box.Io.Take(12).Select(x => "\n    " + x.Name);
                    _toolTip.Content = $"What its functions read and write: {ioButton.Box.Io.Count} endpoint{(ioButton.Box.Io.Count == 1 ? "" : "s")}" +
                        string.Concat(names) + (ioButton.Box.Io.Count > 12 ? "\n    …" : "") + "\nClick: list them, to go to a function";
                    _toolTip.IsOpen = false;
                }
                return;
            }
            if (box?.Key != _hover)
            {
                _hover = box?.Key;
                DrawHover();
                Replay();
            }
            if (box == null)
            {
                _toolTip.IsOpen = false;
                _tip = null;
                return;
            }
            int row = (int)Math.Floor((p.Y - FramesTop(box) + box.ScrollY) / RowHeight); // its rows scrolled
            if (s_topDown && row >= 0 && row < box.Rows.Count)
                row = box.Rows.Count - 1 - row;
            object tip = p.Y < FramesTop(box) || p.Y >= RowsBottom(box) || row < 0 || row >= box.Rows.Count ? box
                : box.Rows[row].Leaf is Leaf l ? l : (object)box.Frames[box.Rows[row].Index];
            if (tip == _tip && _toolTip.IsOpen)
                return;
            _tip = tip;
            if (tip is Leaf leaf)
                _toolTip.Content = (leaf.Full ?? leaf.Label) + (leaf.Via.Count > 0 ? "\nvia " + string.Join("\n    ", leaf.Via) : "") +
                    (Current(box, leaf.Node) is var now && now.Count > 0 && leaf.More == 0 ? $"\nself calls: {now.Count:N0}" : "") + (leaf.More == 0 ? BelowTip(now) : "") +
                    (double.IsNaN(Current(box, leaf.Node).AverageMs) || leaf.More > 0 ? "" : $"\naverage: {Elapsed(Current(box, leaf.Node).AverageMs)}") +
                    (leaf.Node.Endpoint != null ? $"\n{leaf.Node.Endpoint}" : "") +
                    (leaf.More == 0 && Current(box, leaf.Node).WaitEnds is string ends ? "\n" + ends : "") +
                    (leaf.Threads.Count > 0 ? "\n" + string.Join("\n", leaf.Threads.Take(30).Select(Describe)) : $"\nlast {Elapsed(Math.Max(0, (ViewClock.Now - leaf.LastSeen).TotalMilliseconds))} ago");
            else if (tip is CallTreeNode frame && Current(box, frame) is var f)
                _toolTip.Content = f.Function + (f.Count > 0 ? $"\nself calls: {f.Count:N0}" : "") + BelowTip(f) +
                    (double.IsNaN(f.AverageMs) ? "" : $"\naverage: {Elapsed(f.AverageMs)}") + (f.Endpoint != null ? $"\n{f.Endpoint}" : "") + (f.WaitEnds != null ? "\n" + f.WaitEnds : "");
            else if (box.Unseen && box.KindThread == 0)
                _toolTip.Content = "The module loader: these threads were started while their DLL loaded (in DllMain or a global object's\n" +
                    "constructor), on the thread that loaded it (at the program's start, the first call into a delay-loaded DLL, LoadLibrary).";
            else if (box.Starting)
                _toolTip.Content = $"T {box.KindThread}, the program's main thread, makes the global objects (their constructors run before main).\n" +
                    "What ran there is in \"Static initialization\" once main runs.";
            else if (box.Unseen)
                _toolTip.Content = $"T {box.KindThread} started threads before Thread::Insight attached and has made no recorded call since:\n" +
                    "it waits since before the attach (main in a sleep or join), or it has ended.";
            else
                _toolTip.Content = ViewText.Short(box.Kind) +
                    $"\non average {box.Average.ToString("0.0", CultureInfo.CurrentCulture)} threads here over the last {AverageSeconds:0} s" +
                    (box.Threads.Count == 0
                        ? $"\nno thread here now (last {Elapsed((DateTime.Now - box.LastSeen).TotalMilliseconds)} ago; kept until closed: × in its header)"
                        : "\n" + string.Join("\n", box.Threads.OrderBy(t => t.Id).Take(30).Select(Describe)) +
                          (box.Threads.Count > 30 ? $"\n… {box.Threads.Count - 30} more" : "")) +
                    "\nClick the header to select this box.";
            _toolTip.IsOpen = false;
        }

        // "T 4711  waits in WaitForSingleObject 1.2 s (usually 15 ms), lock held by Sensor::run T 4712".
        static string Describe(ThreadNow t)
        {
            var s = t.Status;
            // A thread outside the recorded code (between the callbacks a library calls, idle in a
            // pool): in its kind's box too, without frames.
            if (t.Frames.Count == 0)
                return $"  T {t.Id}{(s.Name != null ? " " + s.Name : "")}  {(s.EventsLost ? LostPlaceText : OutsideText)}";
            var top = t.Frames[t.Frames.Count - 1];
            string where = s.WaitingNode != 0
                ? $"waits in {s.WaitingIn ?? top.Function}" + (s.WaitingSince is DateTime since ? " " + Elapsed((ViewClock.Now - since).TotalMilliseconds) : "") +
                  (double.IsNaN(s.UsualWaitMs) ? "" : $" (usually {Elapsed(s.UsualWaitMs)})")
                : s.LongCall != 0 ? $"runs in {FrameName(top)} for {Elapsed(s.LongCallMs)}" : $"in {FrameName(top)}";
            return $"  T {t.Id}{(t.Status.Name != null ? " " + t.Status.Name : "")}  {where}" + (s.Stuck ? "  " + (s.DeadlockText.Length > 0 ? s.DeadlockText : "stuck").ToUpperInvariant() : s.Overdue ? "  overdue" : "") +
                (s.HeldBy != null ? $", lock held by {ViewText.Short(s.HeldBy)} T {s.HeldById}" : "") +
                string.Concat(s.Chain.Select(c => $"\n      → {(c.Thread.Length > 0 ? ViewText.Short(c.Thread) + " " : "")}{c.Text}"));
        }

        // The before/after main buttons: the one under the mouse, the one pressed (opens on the release over it).
        string? _hoverInit, _pressedInit;
        // The links between threads (as on the All threads page), by the node at each end: a row whose
        // call signals another thread "→ T reader ×12", one woken by another "← T writer SetEvent ×12".
        readonly Dictionary<(string Thread, int Node), List<CallTreeLink>> _linksAt = new Dictionary<(string, int), List<CallTreeLink>>();
        readonly List<(Rect Area, string Thread, int Node)> _linkChips = new List<(Rect, string, int)>();
        Flash? _flash;

        // A link's target, for 2 s after the click: a ring that closes in on its row from far around
        // it (the eye follows it there), then the row pulsing three times, the ring fading. Animated
        // by the render thread (brushes and a clock): the page is not drawn anew for each frame.
        sealed class Flash
        {
            public Box Box = null!;
            public CallTreeNode Node = null!;
            public SolidColorBrush Fill = null!;
            public Pen Ring = null!;
            public AnimationClock Closing = null!;
            public bool Drawn;
        }

        Flash MakeFlash(Box box, CallTreeNode node, Rect row)
        {
            const int Fps = 30;
            var fill = new SolidColorBrush(Theme.C(0xC0, 0xFF, 0xB3, 0x47)) { Opacity = 0 };
            var pulse = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(2) };
            pulse.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.45))));
            for (int i = 0; i < 3; i++) // up and down three times
            {
                pulse.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.45 + i * 0.5 + 0.2))));
                pulse.KeyFrames.Add(new LinearDoubleKeyFrame(i < 2 ? 0.25 : 0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(0.45 + i * 0.5 + 0.5))));
            }
            Timeline.SetDesiredFrameRate(pulse, Fps);
            fill.BeginAnimation(Brush.OpacityProperty, pulse);
            var ringBrush = new SolidColorBrush(Theme.C(0xD9, 0x7A, 0x00));
            var fade = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(2) };
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(1.4))));
            fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromSeconds(2))));
            Timeline.SetDesiredFrameRate(fade, Fps);
            ringBrush.BeginAnimation(Brush.OpacityProperty, fade);
            var far = row;
            far.Inflate(Math.Max(160, row.Width * 0.6), 90);
            var closing = new RectAnimation(far, row, TimeSpan.FromSeconds(0.45))
                { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Timeline.SetDesiredFrameRate(closing, Fps);
            return new Flash { Box = box, Node = node, Fill = fill, Ring = new Pen(ringBrush, 2.5), Closing = closing.CreateClock() };
        }

        // ---- A replay's trail: the steps it took last, numbered; the last one the row it is at now.

        /// <summary>A step of a replay's trail: a thread and the calls it was in then (node keys, the outermost first).</summary>
        public sealed class TrailMark
        {
            public TrailMark(string kind, uint thread, IReadOnlyList<string> path, int number)
            {
                Kind = kind;
                Thread = thread;
                Path = path;
                Number = number;
            }

            public string Kind { get; }
            public uint Thread { get; }
            public IReadOnlyList<string> Path { get; }
            public int Number { get; }

            /// <summary>Where a thread is in a story (its stack now), null: it has no stack there.</summary>
            public static TrailMark? Of(StoryView story, uint thread, int number)
            {
                foreach (var tree in story.CallTrees)
                {
                    var one = tree.PerThread.FirstOrDefault(t => t.ThreadId == thread);
                    if (one == null)
                        continue;
                    var keys = new Dictionary<int, string>();
                    void Walk(CallTreeNode n)
                    {
                        keys[n.Id] = n.Key;
                        foreach (var c in n.Calls)
                            Walk(c);
                    }
                    Walk(tree.Root);
                    return new TrailMark(tree.Thread, thread, one.Current.Where(keys.ContainsKey).Select(id => keys[id]).ToList(), number);
                }
                return null;
            }
        }

        /// <summary>In a replay: a right click on a row offers to start the trail at its function.</summary>
        public bool TrailMenu { get; set; }

        /// <summary>A function picked to start the trail at: its thread kind, its name.</summary>
        public event Action<string, string>? TrailStartRequested;

        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseRightButtonUp(e);
            var at = e.GetPosition(this);
            if (!TrailMenu)
            {
                // A row: selected, its menu (as the toolbar's commands).
                if (RowAt(at) is not (Box rb, int rr))
                    return;
                Focus();
                Select(rb, rr, history: true);
                var rowMenu = RowContextMenu();
                rowMenu.PlacementTarget = this;
                rowMenu.IsOpen = true;
                e.Handled = true;
                return;
            }
            foreach (var b in _boxes.Where(b => !b.Hidden && b.Area.Contains(at)))
                for (int row = 0; row < b.Rows.Count; row++)
                {
                    if (!new Rect(b.Area.X, RowTop(b, row), b.Area.Width, RowHeight).Contains(at) || b.Scrolls && !RowsArea(b).Contains(at))
                        continue;
                    // The row's functions (a chain "push → SetEvent": each of them).
                    var menu = new ContextMenu();
                    foreach (var node in RowNodes(b, b.Rows[row].Index, b.Rows[row].Leaf).Where(n => !n.NoFunction && n.Function.Length > 0))
                    {
                        string kind = b.Kind, function = node.Function;
                        var item = new MenuItem { Header = $"Start stepping at {ViewText.Short(function)} (its next call)" };
                        item.Click += (s, a) => TrailStartRequested?.Invoke(kind, function);
                        menu.Items.Add(item);
                    }
                    if (menu.Items.Count == 0)
                        return;
                    menu.PlacementTarget = this;
                    menu.IsOpen = true;
                    e.Handled = true;
                    return;
                }
        }

        IReadOnlyList<TrailMark> _trail = Array.Empty<TrailMark>();
        bool _trailHandOver;
        (Point From, Point To, AnimationClock Clock, PathGeometry Path)? _trailDot;

        static Brush TrailFill => Theme.Cached("ParallelStacksView.TrailFill", () => Frozen(Theme.C(0x30, 0x37, 0x8A, 0xDD)));
        static Brush TrailBrush => Theme.Cached("ParallelStacksView.TrailBrush", () => Frozen(Theme.C(0x18, 0x5F, 0xA5)));
        static Pen TrailPen => Theme.Cached("ParallelStacksView.TrailPen", () => FrozenPen(Theme.C(0x18, 0x5F, 0xA5), 2));
        static Pen TrailLine => Theme.Cached("ParallelStacksView.TrailLine", () => FrozenPen(Theme.C(0x37, 0x8A, 0xDD), 1.5));
        static Pen TrailChipPen => Theme.Cached("ParallelStacksView.TrailChipPen", () => FrozenPen(Theme.C(0x85, 0xB7, 0xEB), 1));
        static Brush TrailChipFill => Theme.Cached("ParallelStacksView.TrailChipFill", () => Frozen(Theme.C(0xFF, 0xFF, 0xFF)));
        static Brush TrailChipText => Theme.Cached("ParallelStacksView.TrailChipText", () => Frozen(Theme.C(0x18, 0x5F, 0xA5)));

        static Brush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        static Pen FrozenPen(Color c, double width)
        {
            var pen = new Pen(Frozen(c), width);
            pen.Freeze();
            return pen;
        }

        /// <summary>
        /// The trail's last steps, the oldest first, the last the one it is at now. handOver: it came to
        /// that one from another thread (a line from the step before, a dot running along it).
        /// </summary>
        public void SetTrail(IReadOnlyList<TrailMark> marks, bool handOver)
        {
            _trail = marks;
            _trailHandOver = handOver;
            _trailDot = null;
            // The row it is at, inside a folded call: its box opened (once: it stays open).
            if (marks.Count > 0)
            {
                var mark = marks[marks.Count - 1];
                bool In(Box b, int index, Leaf? leaf, string key) => b.Kind == mark.Kind && RowNodes(b, index, leaf).Any(n => n.Key == key);
                for (int i = mark.Path.Count - 1; i >= 0; i--)
                {
                    string key = mark.Path[i];
                    if (_boxes.Any(b => !b.Hidden && b.Rows.Any(r => In(b, r.Index, r.Leaf, key))))
                        break; // shown
                    if (_boxes.Any(b => (b.AllRows ?? b.Rows).Any(r => In(b, r.Index, r.Leaf, key))))
                    {
                        Reveal((b, index, leaf) => In(b, index, leaf, key));
                        ExpandedChanged?.Invoke(this, EventArgs.Empty);
                        InvalidateMeasure();
                        Replay();
                        break;
                    }
                }
            }
            InvalidateVisual();
            // The row it is at: in view.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (_trail.Count > 0 && TrailRow(_trail[_trail.Count - 1]) is var (box, row))
                {
                    ShowRowInBox(box, row);
                    BringIntoView(new Rect(box.Area.X - 40, RowTop(box, row) - 50, box.Area.Width + 80, RowHeight + 100));
                }
            }));
        }

        public void ClearTrail() => SetTrail(Array.Empty<TrailMark>(), false);

        /// <summary>For tests: the trail's steps and the row each is drawn at.</summary>
        public string TrailText() => string.Join("\n", _trail.Select(m =>
            $"{m.Number}: {ViewText.Short(m.Kind)} T{m.Thread}: " + (TrailRow(m) is var (b, row) ? RowText(b, row) : "(no row shown)")));

        string RowText(Box b, int row)
        {
            var (index, leaf) = b.Rows[row];
            return leaf != null ? (leaf.Label.Length > 0 ? leaf.Label : ViewText.Short(leaf.Node.Function)) : ViewText.Short(b.Frames[index].Function);
        }

        // The row a step is shown at: of the calls it was in the deepest one that has a row now (a call
        // inside a folded row, or of a library not shown: the row it is in).
        (Box Box, int Row)? TrailRow(TrailMark mark)
        {
            var boxes = _boxes.Where(b => !b.Hidden && b.Kind == mark.Kind).OrderByDescending(b => b.Threads.Any(t => t.Id == mark.Thread)).ToList();
            for (int i = mark.Path.Count - 1; i >= 0; i--)
                foreach (var b in boxes)
                    for (int row = 0; row < b.Rows.Count; row++)
                        if (RowNodes(b, b.Rows[row].Index, b.Rows[row].Leaf).Any(n => n.Key == mark.Path[i]))
                            return (b, row);
            return null;
        }

        void DrawTrail(DrawingContext dc)
        {
            if (_trail.Count == 0)
                return;
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            // A row scrolled out of its box: at the box's edge (the hand-over's arrow), no mark of its own.
            Rect RowArea(Box b, int row) => new Rect(b.Area.X + 1.5, ShownY(b, RowTop(b, row)) + 0.5, b.Area.Width - 3, RowHeight - 1);
            bool Shown(Box b, int row) => !b.Scrolls || RowTop(b, row) >= FramesTop(b) && RowTop(b, row) + RowHeight <= RowsBottom(b);
            var rows = _trail.Select(TrailRow).ToList();
            int last = _trail.Count - 1;
            // The hand-over: from the row of the step before to the row it is at now.
            if (_trailHandOver && last > 0 && rows[last] is var (toBox, toRow) && rows[last - 1] is var (fromBox, fromRow))
            {
                Rect a = RowArea(fromBox, fromRow), b = RowArea(toBox, toRow);
                Point from, to;
                double bend;
                if (b.Left > a.Right)
                {
                    from = new Point(a.Right, a.Top + a.Height / 2);
                    to = new Point(b.Left - 20, b.Top + b.Height / 2);
                    bend = Math.Max(30, (to.X - from.X) / 2);
                }
                else if (b.Right < a.Left)
                {
                    from = new Point(a.Left - 20, a.Top + a.Height / 2);
                    to = new Point(b.Right, b.Top + b.Height / 2);
                    bend = -Math.Max(30, (from.X - to.X) / 2);
                }
                else
                {
                    // One above the other: around their right sides.
                    from = new Point(a.Right, a.Top + a.Height / 2);
                    to = new Point(b.Right, b.Top + b.Height / 2);
                    bend = 60;
                }
                bool side = !(b.Left > a.Right) && !(b.Right < a.Left);
                var figure = new PathFigure { StartPoint = from, IsClosed = false };
                figure.Segments.Add(new BezierSegment(new Point(from.X + bend, from.Y), new Point(to.X + (side ? bend : -bend), to.Y), to, true));
                if (_trailDot is not var (dotFrom, dotTo, _, _) || dotFrom != from || dotTo != to)
                {
                    var path = new PathGeometry(new[] { figure });
                    path.Freeze();
                    var run = new PointAnimationUsingPath { PathGeometry = path, Duration = TimeSpan.FromSeconds(0.6), FillBehavior = FillBehavior.HoldEnd };
                    Timeline.SetDesiredFrameRate(run, 30);
                    _trailDot = (from, to, run.CreateClock(), path);
                }
                dc.DrawGeometry(null, TrailLine, _trailDot.Value.Path);
                dc.DrawEllipse(TrailBrush, null, to, _trailDot.Value.Clock, 4.5, null, 4.5, null);
            }
            // The steps: a numbered chip left of each row, the last one's row filled and framed.
            var drawn = new HashSet<(Box, int)>();
            for (int i = last; i >= 0; i--)
            {
                if (rows[i] is not var (box, row) || !drawn.Add((box, row)) || !Shown(box, row))
                    continue; // a row passed twice: its latest number
                var area = RowArea(box, row);
                bool now = i == last;
                if (now)
                    dc.DrawRectangle(TrailFill, TrailPen, area);
                var text = new FormattedText(_trail[i].Number.ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                    now ? BoldFont : Font, 10.5, now ? Brushes.White : TrailChipText, dpi);
                double width = Math.Max(16, text.Width + 8);
                var chip = new Rect(area.Left - width - 3, area.Top + (area.Height - 15) / 2, width, 15);
                dc.DrawRoundedRectangle(now ? TrailBrush : TrailChipFill, now ? null : TrailChipPen, chip, 7.5, 7.5);
                dc.DrawText(text, new Point(chip.Left + (chip.Width - text.Width) / 2, chip.Top + (chip.Height - text.Height) / 2));
            }
        }

        // The nodes a row stands for: its frame, or its leaf's call and chain.
        // Each once: a chain mostly ends with the row's own node (each link of it would be counted twice).
        static IEnumerable<CallTreeNode> RowNodes(Box b, int index, Leaf? leaf) =>
            leaf == null ? new[] { b.Frames[index] } : leaf.More > 0 ? Array.Empty<CallTreeNode>()
                : leaf.Chain.Count > 0 && leaf.Chain[leaf.Chain.Count - 1].Id == leaf.Node.Id ? leaf.Chain : leaf.Chain.Append(leaf.Node);

        // A row's links: one chip per other thread kind and way, its count, the box's kind and the node to jump to. A thread in its
        // own box has no chip of its own: "→ Player::run" and "→ Player::run · left player" were two for one SetEvent.
        List<(bool Out, string Thread, long Count, string Labels, string TargetKind, int Target)> RowLinks(Box b, int index, Leaf? leaf)
        {
            var result = new List<(bool, string, long, string, string, int)>();
            if (!HasLinks(b, index, leaf)) // most rows: none (the lists, groups and sorts below were made for every row of a box built)
                return result;
            var links = new List<(bool Out, CallTreeLink Link)>();
            foreach (var n in RowNodes(b, index, leaf))
                if (_linksAt.TryGetValue((b.Kind, n.Id), out var list))
                    foreach (var l in list)
                    {
                        if (l.FromThread == b.Kind && l.FromNode == n.Id)
                            links.Add((true, l));
                        if (l.ToThread == b.Kind && l.ToNode == n.Id)
                            links.Add((false, l));
                    }
            foreach (var g in links.GroupBy(x => (x.Out, ThreadCallTree.WholeKind(x.Out ? x.Link.ToThread : x.Link.FromThread))).OrderBy(g => g.Key.Out ? 1 : 0))
            {
                // To the shared box; to a thread's own one when no other thread is linked.
                string Other(CallTreeLink l) => g.Key.Out ? l.ToThread : l.FromThread;
                var top = g.OrderByDescending(x => Other(x.Link) == g.Key.Item2).ThenByDescending(x => x.Link.Count).First().Link;
                var labels = g.Select(x => x.Link.Label).Where(x => x.Length > 0).Distinct().ToList();
                result.Add((g.Key.Out, g.Key.Item2, g.Sum(x => x.Link.Count),
                    g.Key.Out ? "" : string.Join(", ", labels.Take(2)) + (labels.Count > 2 ? ", …" : ""),
                    Other(top), g.Key.Out ? top.ToNode : top.FromNode));
            }
            return result;
        }

        string ChipText((bool Out, string Thread, long Count, string Labels, string TargetKind, int Target) c) =>
            (c.Out ? "→ " : "← ") + ViewText.Short(c.Thread) + (c.Labels.Length > 0 ? "  " + c.Labels : "") + $"  ×{c.Count:N0}";

        // Measured with every digit an 8 (the widest): the counts in the chips grow with every update, and their digits'
        // widths differ ("×1.111", "×1.118"); a box whose content sat at a 20-px step became 500, 520, 500 px wide every
        // second or two, its count column moving with it. Now it grows only when a count gets a digit more.
        double ChipsWidth(Box b, int index, Leaf? leaf, double dpi)
        {
            // A row of a box built or kept for this update: its chips known (none: no links looked up for each of 155,000
            // rows at every measuring; theirs measured once per text).
            if (leaf != null && leaf.ChipsKnown)
            {
                if (leaf.ChipsShown == null)
                    return 0;
                if (!ReferenceEquals(leaf.ChipsWidthOf, leaf.ChipsShown) || leaf.ChipsDpi != dpi)
                {
                    leaf.ChipsWidth = MeasureChips(b, index, leaf, dpi);
                    leaf.ChipsWidthOf = leaf.ChipsShown;
                    leaf.ChipsDpi = dpi; // its own (the label's was set just before)
                }
                return leaf.ChipsWidth;
            }
            return MeasureChips(b, index, leaf, dpi);
        }

        double MeasureChips(Box b, int index, Leaf? leaf, double dpi) =>
            RowLinks(b, index, leaf).Sum(c => Text(WidestDigits(ChipText(c)), BoldFont, 10, TextBrush, dpi).Width + 12 + 4) is double w && w > 0 ? w + 4 : 0;

        static string WidestDigits(string s)
        {
            var chars = s.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
                if (chars[i] >= '0' && chars[i] <= '9')
                    chars[i] = '8';
            return new string(chars);
        }

        // A row's chips with its two arrows and a number (links in what it hides) before them.
        double RowChipsWidth(Box b, int row, double dpi) =>
            ChipsWidth(b, b.Rows[row].Index, b.Rows[row].Leaf, dpi) +
            (CutOff(b, b.Rows[row].Index, b.Rows[row].Leaf) ? DeeperWidth(dpi) + 10 + 8 : 0) + // either caption (it changes with the time)
            (row < b.LinksIn.Length && b.LinksIn[row] > 0 ? Text(WidestDigits(b.LinksIn[row].ToString()), Font, 10.5, LinksInBrush, dpi).Width + LinksInIcon + 10 + 8 : 0);

        const double LinksInIcon = 15; // its two arrows

        // The wider of the "record deeper" chip's captions (measured once per dpi: a row cut off at the recording depth each).
        double DeeperWidth(double dpi)
        {
            if (_deeperWidthDpi != dpi)
            {
                _deeperWidth = Math.Max(Text("record deeper", Font, 10.5, LinksInBrush, dpi).Width, Text("recording deeper…", Font, 10.5, LinksInBrush, dpi).Width);
                _deeperWidthDpi = dpi;
            }
            return _deeperWidth;
        }
        double _deeperWidth, _deeperWidthDpi;

        // A row cut off at the recording depth (what it calls is not recorded): "record deeper" at it,
        // a click records 2 more levels from now on; "recording deeper…" until its calls come.
        static bool CutOff(Box b, int index, Leaf? leaf) => (leaf == null ? b.Frames[index] : leaf.More > 0 ? null : leaf.Node) is CallTreeNode n && n.Truncated;
        DateTime _deeperAsked;
        string DeeperText => (DateTime.Now - _deeperAsked).TotalSeconds < 10 ? "recording deeper…" : "record deeper";
        readonly List<Rect> _deeperChips = new List<Rect>();

        // The links in what a folded row hides: opened where they are (in its box and the boxes below).
        readonly List<(Rect Area, Box Box)> _linksInChips = new List<(Rect, Box)>();

        void OpenLinksIn(Box box)
        {
            var scope = new HashSet<string>(StringComparer.Ordinal);
            void Add(Box x)
            {
                scope.Add(x.Key);
                foreach (var c in x.AllChildren ?? x.Children)
                    Add(c);
            }
            Add(box);
            Reveal((x, index, leaf) => scope.Contains(x.Key) && RowLinks(x, index, leaf).Count > 0);
            ExpandedChanged?.Invoke(this, EventArgs.Empty);
            InvalidateMeasure();
            InvalidateVisual();
            Replay();
        }

        // To the row of another thread's call (a link's other end): its box opened where it was
        // folded, scrolled to, the row flashed.
        /// <summary>After a layout (the boxes and their endpoints anew): the endpoints windows update.</summary>
        internal event Action? LaidOut;

        /// <summary>The I/O panel, while it shows a box (for the snapshots).</summary>
        public FrameworkElement? EndpointsShown => _endpoints != null && _endpoints.BoxKey.Length > 0 ? _endpoints : null;

        /// <summary>The I/O panel to place (docked on the workspace's right): asked for when a box's I/O is opened and the panel
        /// is not floating. No host takes it (no handler, or it leaves it without a parent): it floats.</summary>
        public event Action<EndpointsPanel>? EndpointsDockRequested;
        /// <summary>The I/O panel leaves its place (floats, or is closed): the host hides that place.</summary>
        public event Action<EndpointsPanel>? EndpointsUndocked;

        /// <summary>A box's I/O shown in the I/O panel (a panel on the right, not a window over the box).</summary>
        public string OpenEndpoints(string boxKey)
        {
            if (_endpoints == null)
            {
                var panel = new EndpointsPanel(this);
                panel.DockRequested += () => Dock(panel);
                panel.Undocking += () => EndpointsUndocked?.Invoke(panel);
                panel.ClosedByUser += () => EndpointsUndocked?.Invoke(panel);
                _endpoints = panel;
            }
            bool again = _endpoints.BoxKey == boxKey;
            if (!_endpoints.Floating)
                Dock(_endpoints);
            _endpoints.Show(boxKey);
            return again ? "shown again" : "opened";
        }

        /// <summary>The I/O panel closed (docked or floating).</summary>
        public void CloseEndpoints() => _endpoints?.Close();

        /// <summary>Prefer the selected box, even when it has no I/O to show.</summary>
        public string? EndpointsBox(string? wanted) =>
            wanted != null && _boxes.Any(b => !b.Hidden && b.Key == wanted) ? wanted : _boxes.FirstOrDefault(b => !b.Hidden && b.Original == null && b.Io.Count > 0)?.Key;

        /// <summary>The I/O panel made anew in the theme now (its brushes are the theme's when made), the same box, docked or
        /// floating as it was (after a theme switch it mixed both themes).</summary>
        public void RestyleEndpoints()
        {
            if (_endpoints == null)
                return;
            var old = _endpoints;
            string key = old.BoxKey;
            bool floating = old.Floating;
            _endpoints = null;
            old.Close();
            old.Detach();
            if (key.Length == 0)
                return;
            OpenEndpoints(key);
            if (floating)
                _endpoints!.Float();
        }

        void Dock(EndpointsPanel panel)
        {
            EndpointsDockRequested?.Invoke(panel);
            if (panel.Parent == null)
                panel.Float();
        }

        /// <summary>For tests: the I/O panel of the first box of a kind with I/O opened, the first function that uses a file or
        /// connection whose name has that text selected (as a click in the panel); then steps ("click data, Left, filter csv"), the lines after
        /// each.</summary>
        public string TestEndpoint(string kind, string endpoint, string? steps = null)
        {
            var (b, end) = _boxes.Where(x => !x.Hidden && x.Io.Count > 0 && x.Kind.Contains(kind)).Select(x => (Box: x,
                End: IoTreeOf(x.Key).Tree.SelectMany(n => n.All()).FirstOrDefault(n => n.Kind == IoNodeKind.End && n.Full.Contains(endpoint)))).FirstOrDefault(x => x.End != null);
            if (b == null || end == null)
                return $"endpoints: no box of {kind} with {endpoint}";
            OpenEndpoints(b.Key);
            string fresh = _endpoints!.ShownText(); // as it opens (a step "fresh"): the rest with all of it open
            _endpoints.SetAll(true);
            var use = (EndpointUse)end.Children[0].Use!;
            _endpoints!.Select(end.Children[0].Key);
            if (steps != null)
                return $"endpoints of {b.Key}: " + string.Join(" || ", steps.Split(',').Select(step =>
                {
                    if (step.Trim() == "fresh")
                        return "fresh => " + fresh;
                    _endpoints.TestStep(step.Trim());
                    return $"{step.Trim()} => {_endpoints.ShownText()} | {_endpoints.SelectedText}";
                }));
            return $"endpoint {end.Full}: {(use.Reads ? "reads" : "writes")} {use.Function}: " + (ShowEndpointUse(b.Key, use.Node) ?? "shown") + "; " + _endpoints.ShownText();
        }

        // A box's files and connections as a tree, the functions that read and write each at it (its hidden rows' too), for the
        // I/O panel.
        internal (string Title, List<IoNode> Tree) IoTreeOf(string boxKey)
        {
            var b = _boxes.FirstOrDefault(x => x.Key == boxKey);
            if (b == null)
                return ("(box closed)", new List<IoNode>());
            string title = Header(b) + (b.Alias.Length > 0 ? $" ({b.Alias})" : "");
            var ends = new Dictionary<string, (IoNode End, List<EndpointUse> Uses)>(StringComparer.Ordinal);
            var chains = new Dictionary<int, (List<string> Own, List<string> All)>();
            foreach (var leaf in (b.AllRows ?? b.Rows).Select(r => r.Leaf).Where(l => l != null && l.Io.Count > 0).Distinct().OrderBy(l => l!.Io[0].In ? 0 : 1))
            {
                var node = leaf!.Chain.Count > 0 ? leaf.Chain[0] : leaf.Node; // the function that makes the call
                var now = Current(b, leaf.Node);
                foreach (var (key, kind, name, count) in EndpointUse.CallsOf(now))
                {
                    if (!ends.TryGetValue(key, out var end))
                        ends[key] = end = (new IoNode(IoNodeKind.End, name, key, name, kind), new List<EndpointUse>());
                    if (end.Uses.Any(u => u.CountNode!.Id == leaf.Node.Id))
                        continue; // the same call in another row
                    if (!chains.ContainsKey(leaf.Node.Id))
                        chains[leaf.Node.Id] = CallerChain(b, node);
                    end.Uses.Add(new EndpointUse
                    {
                        // Made in library code (printf): named by the program's function that called that.
                        Function = node.IsLibrary && node.Os == OsKind.None ? FrameName(leaf.Node) : leaf.Bare ?? leaf.Label, Reads = leaf.Io[0].In, Kind = leaf.Node.Os, Count = count, Node = node.Id,
                        Source = SourceFor(b, node), CountNode = leaf.Node, End = key, Version = now.EndCalls.Version,
                    });
                }
            }
            // Many files used by the same functions: their callers named once.
            var named = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var (end, uses) in ends.Values)
            {
                string same = string.Join(",", uses.Select(u => u.CountNode!.Id));
                if (named.TryGetValue(same, out var callers))
                    for (int i = 0; i < uses.Count; i++)
                        uses[i].Callers = callers[i];
                else
                {
                    NameCallers(uses, uses.Select(u => chains[u.CountNode!.Id]).ToList());
                    named[same] = uses.Select(u => u.Callers).ToArray();
                }
                foreach (var use in uses)
                    end.Children.Add(new IoNode(IoNodeKind.Function, use.Name, $"{end.Key}|{use.CountNode!.Id}", use.Name, end.End)
                        { Use = use, Reads = use.Reads ? use.Count : 0, Writes = use.Reads ? 0 : use.Count });
            }
            return (title, IoTree.Build(ends.Values.Select(e => e.End)));
        }

        // A call's callers, nearest first: the program's own functions (library frames left out), and all of them, named short.
        (List<string> Own, List<string> All) CallerChain(Box b, CallTreeNode node)
        {
            var own = new List<string>();
            var all = new List<string>();
            string key = node.Key;
            for (int cut = key.LastIndexOf('/'); cut > 0; cut = key.LastIndexOf('/', cut - 1))
            {
                string prefix = key.Substring(0, cut);
                string name = prefix.Substring(prefix.LastIndexOf('/') + 1);
                if (name.Length == 0 || name.StartsWith("[", StringComparison.Ordinal))
                    continue;
                all.Add(ViewText.Short(name));
                if (!(_current.TryGetValue((b.Kind, prefix), out var caller) && caller.IsLibrary))
                    own.Add(ViewText.Short(name));
            }
            return (own.Count > 0 ? own : all, all);
        }

        // The callers shown per function of an endpoint (two WriteFile lines said the same): the nearest two
        // of the program's own functions, more where the same function would read the same, outermost first ("onHeartbeat →
        // report").
        // Still the same with all of the own callers (paths apart only in library frames): all frames then. Still the same
        // (names that read the same when short): numbered.
        static void NameCallers(List<EndpointUse> uses, List<(List<string> Own, List<string> All)> chains)
        {
            var chain = chains.Select(c => c.Own).ToArray();
            var depth = chain.Select(c => Math.Min(2, c.Count)).ToArray();
            var labels = new string[uses.Count];
            void Label(int i) => labels[i] = string.Join(" → ", chain[i].Take(depth[i]).Reverse());
            for (int i = 0; i < uses.Count; i++)
                Label(i);
            List<List<int>> Same() => Enumerable.Range(0, uses.Count).GroupBy(i => (uses[i].Function, uses[i].Kind, labels[i]))
                .Where(g => g.Count() > 1).Select(g => g.ToList()).ToList();
            for (bool changed = true; changed;) // each round a label longer or the chain switched: ends
            {
                changed = false;
                foreach (var same in Same())
                    foreach (int i in same)
                    {
                        if (depth[i] < chain[i].Count)
                            depth[i]++;
                        else if (!ReferenceEquals(chain[i], chains[i].All) && chains[i].All.Count > chain[i].Count)
                        {
                            chain[i] = chains[i].All;
                            depth[i] = Math.Min(chain[i].Count, depth[i] + 1);
                        }
                        else
                            continue;
                        Label(i);
                        changed = true;
                    }
            }
            foreach (var same in Same())
                for (int k = 0; k < same.Count; k++)
                    labels[same[k]] += (labels[same[k]].Length > 0 ? " " : "") + $"(path {k + 1})";
            for (int i = 0; i < uses.Count; i++)
                uses[i].Callers = labels[i];
        }

        // The function whose source a row opens (SourceOpener.For), its callers by its path.
        CallTreeNode? SourceFor(Box b, CallTreeNode node)
        {
            IEnumerable<CallTreeNode> Callers()
            {
                string key = node.Key;
                for (int cut = key.LastIndexOf('/'); cut > 0; cut = key.LastIndexOf('/', cut - 1)) // (a '/' in a name: no call there)
                    if (_current.TryGetValue((b.Kind, key.Substring(0, cut)), out var up))
                        yield return up;
            }
            return SourceOpener.For(node, Callers());
        }

        /// <summary>An OS call's calls now (the page's numbers of this update): the I/O panel's counts between layouts.</summary>
        internal CallTreeNode? CallNow(string boxKey, CallTreeNode os)
        {
            var b = _boxes.FirstOrDefault(x => x.Key == boxKey);
            return b == null ? null : Current(b, os);
        }

        // A function of a box's endpoint shown in the box (opened, scrolled to, flashed); null when shown, else why not.
        internal string? ShowEndpointUse(string boxKey, int node)
        {
            var b = _boxes.FirstOrDefault(x => x.Key == boxKey);
            if (b == null)
                return "Its box is closed.";
            string? why = null;
            var status = Status;
            Status = text => why = text;
            try
            {
                JumpToCall(b.Kind, node, inBox: b.Key);
            }
            finally
            {
                Status = status;
            }
            return why;
        }

        /// <summary>A call's row shown (its box picked, its fold opened, scrolled to, flashed): the left pane's lists. Its
        /// callers (nearest first) when it has no row (hidden with its library): the nearest one that has.</summary>
        public void ShowCall(string thread, IReadOnlyList<int> nodeAndCallers)
        {
            for (int i = 0; i < nodeAndCallers.Count; i++)
                if (JumpToCall(thread, nodeAndCallers[i], quiet: true))
                {
                    if (i > 0)
                        Status?.Invoke($"{ViewText.Short(thread)}: that call has no row (its library unchecked in the Libraries pane?): its caller shown.");
                    return;
                }
            Status?.Invoke($"{ViewText.Short(thread)}: that call has no box now (closed, or its thread kind has none).");
        }

        // A jump from I/O stays in that exact box, even if its call is folded and visible in another box.
        bool JumpToCall(string thread, int node, bool quiet = false, string? inBox = null)
        {
            if (inBox == null)
                EnsurePicked(thread);
            bool Target(Box b) => b.Kind == thread && (inBox == null || b.Key == inBox);
            bool Has(Box b, int index, Leaf? leaf) => Target(b) && RowNodes(b, index, leaf).Any(n => n.Id == node);
            (Box, int)? Find()
            {
                foreach (var b in _boxes.Where(b => !b.Hidden && Target(b)))
                    for (int row = 0; row < b.Rows.Count; row++)
                        if (Has(b, b.Rows[row].Index, b.Rows[row].Leaf))
                            return (b, row);
                return null;
            }
            var found = Find();
            if (found == null && _boxes.Any(b => (b.AllRows ?? b.Rows).Any(r => Has(b, r.Index, r.Leaf))))
            {
                Reveal(Has);
                ExpandedChanged?.Invoke(this, EventArgs.Empty);
                InvalidateMeasure();
                Replay();
                found = Find();
            }
            if (found is not (Box box, int at))
            {
                if (!quiet)
                    Status?.Invoke($"{ViewText.Short(thread)}: that call has no box now (closed, or its thread kind has none).");
                return false;
            }
            ShowRowInBox(box, at);
            Select(box, at, history: true); // stays selected (an I/O line's call too); Back goes to the row the jump came from
            var rowArea = new Rect(box.Area.X + 1.5, RowTop(box, at) + 0.5, box.Area.Width - 3, RowHeight - 1);
            var flash = _flash = MakeFlash(box, RowNodes(box, box.Rows[at].Index, box.Rows[at].Leaf).First(n => n.Id == node), rowArea);
            var area = new Rect(box.Area.X - 40, RowTop(box, at) - 60, box.Area.Width + 80, RowHeight + 120);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => BringIntoView(area)));
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.1) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                if (_flash == flash) // not a newer jump's
                    _flash = null;
                InvalidateVisual();
            };
            timer.Start();
            InvalidateVisual();
            return true;
        }

        /// <summary>
        /// The box of a thread kind (thread 0), or the one a thread is in now: its band opened, scrolled
        /// to, flashed. Null when it was found, else why not (for the status line).
        /// </summary>
        public string? JumpToKind(string kind, uint thread)
        {
            Box? Find(bool hiddenToo)
            {
                Box? found = null;
                if (thread != 0)
                    found = _boxes.Where(b => (hiddenToo || !b.Hidden) && b.Threads.Any(t => t.Id == thread)).OrderByDescending(b => b.Frames.Count).FirstOrDefault();
                return found ?? _boxes.FirstOrDefault(b => (hiddenToo || !b.Hidden) && b.Kind == kind && b.Root == b) ?? _boxes.FirstOrDefault(b => (hiddenToo || !b.Hidden) && b.Kind == kind);
            }
            var box = Find(false);
            if (box == null && Find(true) is Box hidden)
            {
                // In a closed band or namespace: those opened.
                IEnumerable<Group> All(Group g) => new[] { g }.Concat(g.Children.SelectMany(All));
                bool opened = false;
                foreach (var g in _groups.SelectMany(All).Where(g => g.Roots.Contains(hidden.Root ?? hidden) || All(g).Any(c => c.Roots.Contains(hidden.Root ?? hidden))))
                    opened |= _collapsed.Remove(g.Key);
                if (opened)
                {
                    Layout();
                    InvalidateMeasure();
                    Replay();
                    box = Find(false);
                }
            }
            if (box == null)
                return $"{ViewText.Short(kind)}: no box shown on the parallel stacks (no recorded calls, folded away, or closed).";
            int row = thread != 0 ? Math.Max(0, Enumerable.Range(0, box.Rows.Count).LastOrDefault(r =>
                (box.Rows[r].Leaf?.Threads ?? box.EndingAt[box.Rows[r].Index]).Any(t => t.Id == thread))) : 0;
            if (box.Rows.Count > 0)
            {
                ShowRowInBox(box, row);
                var rowArea = new Rect(box.Area.X + 1.5, RowTop(box, row) + 0.5, box.Area.Width - 3, RowHeight - 1);
                var node = RowNodes(box, box.Rows[row].Index, box.Rows[row].Leaf).FirstOrDefault();
                if (node != null)
                {
                    var flash = _flash = MakeFlash(box, node, rowArea);
                    var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2.1) };
                    timer.Tick += (s, e) =>
                    {
                        timer.Stop();
                        if (_flash == flash)
                            _flash = null;
                        InvalidateVisual();
                    };
                    timer.Start();
                }
            }
            var area = new Rect(box.Area.X - 40, box.Area.Y - 40, box.Area.Width + 80, Math.Min(box.Area.Height + 80, 600));
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => BringIntoView(area)));
            InvalidateVisual();
            return null;
        }

        /// <summary>For tests: the first link chip on the page clicked; what it was.</summary>
        public string JumpFirstLink() => WithAllDrawn(JumpFirstLinkNow);

        // For tests that look for a row's chips or menu anywhere on the page: all rows drawn while they look (only the rows
        // near the window are drawn, and only those have chips and menus to find).
        string WithAllDrawn(Func<string> test)
        {
            bool before = DrawAll;
            DrawAll = true;
            InvalidateVisual();
            UpdateLayout();
            try
            {
                return test();
            }
            finally
            {
                DrawAll = before;
                InvalidateVisual();
            }
        }

        string JumpFirstLinkNow()
        {
            if (_linkChips.Count == 0)
                return "no link chips";
            var (_, thread, node) = _linkChips[0];
            JumpToCall(thread, node);
            return $"jumped to {thread} node {node}";
        }

        /// <summary>A line for the status bar (a jump that found nothing).</summary>
        public event Action<string>? Status;

        // The boxes' × (closes it), the one under the mouse.
        readonly List<(Rect Area, Box Box)> _closeButtons = new List<(Rect, Box)>();
        string? _hoverClose;
        CallTreeNode? _pressedName; // a function's name pressed: opened in the source on the release over it
        StoryView? _lastStory;
        // The update the page's rows and kinds were built from (_lastStory may be newer: ShowNumbers): the search and the
        // modules follow what the page shows (a newer update's kind is not in the overview until a page is built).
        StoryView? _pageStory;

        // Closes a box: what was seen in it is forgotten (its places, but where threads are now), and
        // the page is built again; it comes back when its calls are made again.
        /// <summary>
        /// Updates come (attached, or a replay): a box with threads in it now comes back at the next one,
        /// so only its places without threads are closed. Not live (detached, the program ended): all
        /// its places are closed, and stay closed (the last picture's threads do not bring them back).
        /// </summary>
        public bool Live { get; set; } = true;

        /// <summary>
        /// The program ended (not detached: its threads may go on then): all its threads ended with it, every kind and box
        /// is shown ended (red). Kinds were red only 10 s after their last thread, boxes 60 s, judged when a page was built:
        /// no page comes after the end, the threads that ended in its last seconds or with it stayed as they were (a large program).
        /// </summary>
        public bool ProgramEnded { get; set; }

        // A global object's constructor or destructor (the compiler's function: "dynamic initializer for 'x'").
        static bool IsStaticInit(string function) =>
            function.IndexOf("dynamic initializer for", StringComparison.Ordinal) >= 0 || function.IndexOf("dynamic atexit destructor for", StringComparison.Ordinal) >= 0;

        readonly HashSet<string> _closed = new HashSet<string>(StringComparer.Ordinal);

        // THREADINSIGHT_TRACE_WIDTH: a box's width when it changes, and what it is made of (%TEMP%\threadinsight-width.log).
        static readonly bool s_traceWidth = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("THREADINSIGHT_TRACE_WIDTH"));
        readonly Dictionary<string, double> _tracedWidth = new Dictionary<string, double>(StringComparer.Ordinal);

        void TraceWidth(Box b, double width, double columns, double dpi)
        {
            if (_tracedWidth.TryGetValue(b.Key, out double before) && before == b.Width)
                return;
            _tracedWidth[b.Key] = b.Width;
            int widest = -1;
            double most = 0;
            for (int row = 0; row < b.Rows.Count; row++)
            {
                var (index, leaf) = b.Rows[row];
                double w = Text(RowLabel(b, index, leaf), NameBoldFont, NameSize, TextBrush, dpi).Width + 12 + columns + b.ToggleRoom + b.Nest[row] * OpenIndent +
                    (b.MoreCount[row] > 0 ? Text(MoreText(b, row), Font, 11, DimTextBrush, dpi).Width : 0) + RowChipsWidth(b, row, dpi);
                if (w > most)
                    (most, widest) = (w, row);
            }
            string widestText = widest < 0 ? "-" : $"row {widest} \"{RowLabel(b, b.Rows[widest].Index, b.Rows[widest].Leaf)}\" nest {b.Nest[widest]} more {(b.MoreCount[widest] > 0 ? MoreText(b, widest) : "-")} chips {RowChipsWidth(b, widest, dpi):0}";
            try
            {
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "threadinsight-width.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} {b.Key}: {(double.IsNaN(before) || before == 0 ? "-" : before.ToString("0"))} -> {b.Width:0}; content {width:0} (widest {most:0}: {widestText}); " +
                    $"rows {b.Rows.Count}, indent {b.Indent:0} (loops {b.Loops.Count}: {string.Join(" ", b.Loops.Select(l => l.Label))}), gutter {b.Gutter:0}, toggles {b.ToggleRoom:0}, " +
                    $"outside {(b.Outside != null ? "yes" : "no")}, now lines {b.NowLines.Count}, note {(b.Note != null ? "yes" : "no")}{Environment.NewLine}");
            }
            catch (System.IO.IOException)
            {
            }
        }

        // THREADINSIGHT_TRACE_OWN: what happens to the own boxes (%TEMP%\threadinsight-own.log), to find why one is gone.
        static readonly bool s_traceOwn = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("THREADINSIGHT_TRACE_OWN"));
        static void TraceOwn(string line)
        {
            if (!s_traceOwn)
                return;
            try
            {
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "threadinsight-own.log"), $"{DateTime.Now:HH:mm:ss.fff} {line}{Environment.NewLine}");
            }
            catch (System.IO.IOException)
            {
            }
        }

        // A box closed: when it comes back its rows are folded as at first, scrolled to the top (closing
        // it should also fold all). Its frames, chains and calls opened or folded by the user, its children boxes' too.
        void FoldAllOf(Box box)
        {
            var prefixes = new List<string>();
            void Add(Box b)
            {
                prefixes.Add(b.Key + "|");
                _boxScroll.Remove(b.Key);
                _boxScrollX.Remove(b.Key);
                foreach (var c in b.AllChildren ?? b.Children)
                    Add(c);
            }
            Add(box);
            bool Of(string key) => prefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal));
            if (_expanded.RemoveWhere(Of) + _openedChains.RemoveWhere(Of) + _openedFrames.RemoveWhere(Of) + _foldedFrames.RemoveWhere(Of) > 0)
                _foldVersion++; // a kept box of it is folded anew
        }

        void CloseBox(Box box)
        {
            // A thread's own box: the thread back in its kind's box. Here, for its × and the middle button alike (only the ×
            // did it: the middle button took the box's kind out of the workspace as a whole, and the box stayed while the kind's
            // other box went or came back; a middle click on B5 opened B3).
            if (box.OwnFrom == null && ThreadCallTree.IsSplitName(box.Kind, out _, out uint ownThread))
            {
                RequestSplit(ownThread, false);
                return;
            }
            if (SelectedBoxKey == box.Key)
                ClearSelection();
            FoldAllOf(box);
            // The workspace: a box is there because its thread kind is picked; its × takes the kind out (it only took
            // the box's places away, and with threads in it refused: the box stayed).
            string kind = (box.Root ?? box).Kind;
            TraceOwn($"close: {box.Key} (own from {box.OwnFrom ?? "-"}), kind {kind}, own boxes {_ownBoxes.Count}");
            if (box.OwnFrom != null)
            {
                _ownBoxes.RemoveAll(o => o.Kind == box.Kind && o.Key == box.OwnFrom && o.Thread == box.OwnThread);
                WantThreads();
                Rebuild();
                return;
            }
            if (!ShowIdle && _picked.Contains(kind))
            {
                TogglePick(kind);
                return;
            }
            if (Live && box.Places.Any(p => p.Now.Count > 0))
                Status?.Invoke("This box has threads in it now: it would come back at the next update. Freeze or Detach first to close it.");
            foreach (var p in box.Places.Where(p => !Live || p.Now.Count == 0))
            {
                _places.Remove(p.Key);
                if (!Live)
                    _closed.Add(p.Key);
            }
            if (_lastStory != null)
                Show(_lastStory);
        }
        static Brush EndedMarkerFill => Theme.Cached("ParallelStacksView.EndedMarkerFill", () => Freeze(new SolidColorBrush(Theme.C(0xC0, 0x39, 0x2B))));
        static Pen EndedMarkerPen => Theme.Cached("ParallelStacksView.EndedMarkerPen", () => Freeze(new Pen(Freeze(new SolidColorBrush(Theme.C(0x8E, 0x23, 0x18))), 1.2)));
        static Brush HeaderGlyphOffBrush => Theme.Cached("ParallelStacksView.HeaderGlyphOffBrush", () => Freeze(new SolidColorBrush(Theme.C(0xB8, 0xBE, 0xC8))));
        static Pen IoButtonPen => Theme.Pen("FieldLine", 1);
        static Pen ButtonHoverPen => Theme.Cached("ParallelStacksView.ButtonHoverPen", () => Freeze(new Pen(Freeze(new SolidColorBrush(Theme.C(0x00, 0x78, 0xD4))), 1)));

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (_resize != null)
            {
                EndResize(true);
                e.Handled = true;
                return;
            }
            if (_move != null)
            {
                EndMove(true);
                e.Handled = true;
                return;
            }
            if (_downArmed)
            {
                _downArmed = false;
                var up = e.GetPosition(this);
                if (Math.Abs(up.X - _downAt.X) <= 5 && Math.Abs(up.Y - _downAt.Y) <= 5)
                    Click(_downAt, e);
                e.Handled = true;
                return;
            }
            if (_pressedName != null)
            {
                var node = _pressedName;
                _pressedName = null;
                ReleaseMouseCapture();
                if (_nameAreas.Any(a => a.Node == node && a.Area.Contains(e.GetPosition(this))))
                    SourceRequested?.Invoke(node);
                e.Handled = true;
                return;
            }
            if (_pressedInit != null)
            {
                string module = _pressedInit;
                _pressedInit = null;
                ReleaseMouseCapture();
                DrawHover();
                if (_initButtons.Any(t => t.Module == module && t.Area.Contains(e.GetPosition(this))))
                    InitExitRequested?.Invoke(module);
                e.Handled = true;
                return;
            }
            base.OnMouseLeftButtonUp(e);
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            _downArmed = false; // released outside: no click
            _hoverClose = null;
            _hoverIo = null;
            if (_hoverInit != null && _pressedInit == null)
            {
                _hoverInit = null;
                DrawHover();
            }
            _hoverGroup = null;
            _hoverMenu = null;
            _hoverName = null;
            HoverBox(null);
            // Its menu a moment longer (the mouse past the window's edge on its way back to it), as off its row.
            _menuTimer?.Stop();
            _hoverRow = null;
            _hoverMenuItem = -1;
            if (_menuRow != null)
                WaitToHideMenu();
            DrawHover();
            _toolTip.IsOpen = false;
            _tip = null;
            if (_hover != null)
            {
                _hover = null;
                DrawHover();
                Replay();
            }
        }

        readonly List<(Rect Area, string Key)> _toggles = new List<(Rect, string)>();
        readonly List<(Rect Area, string Box, bool Open)> _boxButtons = new List<(Rect, string, bool)>();
        readonly List<(Rect Area, string Box, bool Open)> _boxExpandAll = new List<(Rect, string, bool)>();

        /// <summary>For tests: a click (press and release) at the middle of the first box's ⊞; what it was registered as.</summary>
        public string TestClickExpandAll()
        {
            if (_boxExpandAll.Count == 0)
                return "no expand-all button registered";
            var at = new Point(_boxExpandAll[0].Area.X + _boxExpandAll[0].Area.Width / 2, _boxExpandAll[0].Area.Y + _boxExpandAll[0].Area.Height / 2);
            Click(at, new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            return $"clicked {_boxExpandAll.Count} button(s) at {at}";
        }

        /// <summary>For tests: the row menu's "own box" on the first call of a function in a kind's box (names containing these).</summary>
        /// <summary>
        /// For tests: the threads' menu of the first box whose kind contains this text opened and the button clicked (as the
        /// mouse would) whose "thread label>button" contains this text ("left player>Own box"): what the menu listed and what
        /// was clicked. "close": the × of the first thread's own box of the kind clicked.
        /// </summary>
        public string TestThreadsMenu(string kind, string item)
        {
            if (item == "wait")
                return "waited"; // for tests: a click later
            if (item == "close")
                return TestCloseBox(kind + " · T");
            if (item == "ownclose") // the × of a call's own box for one thread
                return _closeButtons.FirstOrDefault(c => c.Box.OwnThread != 0) is { Box: { } callBox } closing
                    ? ClickAt(closing.Area, callBox.Key) : "close: no call's own box of a thread";
            if (item == "middle")
                return TestMiddleClose(kind + " · T");
            if (item == "middlebox" || item == "middlerow") // on the header of the kind's box, on its first function
                return TestMiddleClose(kind, item == "middlerow");
            if (item.StartsWith("move>", StringComparison.Ordinal))
                return TestMoveBox(kind, item.Substring(5));
            // "ownbox>f": the own box of the first call of f in the kind's box; "own:...": the item in a call's own box's menu.
            if (item.StartsWith("ownbox>", StringComparison.Ordinal))
                return TestOwnBox(kind, item.Substring(7));
            bool inOwn = item.StartsWith("own:", StringComparison.Ordinal);
            if (inOwn)
                item = item.Substring(4);
            var (area, box) = _menus.FirstOrDefault(m => m.Box.Kind.IndexOf(kind, StringComparison.Ordinal) >= 0 && (m.Box.OwnFrom != null) == inOwn);
            if (box == null)
                return $"threads menu: no box of {kind}";
            OpenPick(box, area);
            var root = (_pick.Child as Border)?.Child as ScrollViewer;
            var lines = (root?.Content as StackPanel)?.Children.OfType<StackPanel>().ToList() ?? new List<StackPanel>();
            string listed = string.Join(" | ", lines.Select(l => string.Join(" ", l.Children.OfType<FrameworkElement>()
                .Select(c => c is TextBlock x ? x.Text : c is Border { Child: TextBlock y } ? "[" + y.Text + "]" : ""))));
            var buttons = lines.SelectMany(l => l.Children.OfType<Border>()).Where(x => x.Child is TextBlock).ToList();
            var hit = buttons.FirstOrDefault(x => ((x.Child as TextBlock)?.Tag as string ?? "").IndexOf(item, StringComparison.Ordinal) >= 0);
            if (hit == null)
            {
                _pick.IsOpen = false;
                return $"threads menu of {box.Kind}: [{listed}], no {item}";
            }
            hit.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            return $"threads menu of {box.Kind}: [{listed}], clicked {(hit.Child as TextBlock)?.Tag}";
        }

        /// <summary>
        /// For tests: the box of this kind dragged by its header and dropped just left of the first other box whose kind
        /// contains target (as the mouse would), just below it ("under " and the target) or right of it ("after "): where it went.
        /// </summary>
        public string TestMoveBox(string kind, string target)
        {
            bool under = target.StartsWith("under ", StringComparison.Ordinal), after = target.StartsWith("after ", StringComparison.Ordinal);
            if (under || after)
                target = target.Substring(6);
            var box = _boxes.FirstOrDefault(b => !b.Hidden && b.Original == null && b.Kind == kind);
            var to = _boxes.FirstOrDefault(b => !b.Hidden && b.Original == null && b != box && b.Kind.IndexOf(target, StringComparison.Ordinal) >= 0);
            if (box == null || to == null)
                return $"move: no box {(box == null ? kind : target)}";
            var root = _roots.FirstOrDefault(r => Subtree(r).Contains(box)) ?? box;
            var from = new Point(box.Area.X + 40, box.Area.Y + HeaderHeight / 2);
            var at = under ? new Point(to.Area.Left + to.Area.Width / 2, to.Area.Bottom + 20) : new Point(after ? to.Area.Right + 2 : to.Area.Left - 2, to.Area.Top + 40);
            var move = new Move { Box = box, Root = root, From = from };
            move.Outline = new Rect(Math.Max(0, box.Area.X + at.X - from.X), Math.Max(0, box.Area.Y + at.Y - from.Y), box.Area.Width, box.Area.Height);
            move.Slot = SlotAt(at, root);
            string slot = move.Slot is Slot s ? $"row {s.Row}{(s.NewRow ? " (new)" : "")} before {s.Before?.Kind ?? "-"} after {s.After?.Kind ?? "-"}, bar at {s.Marker.X:0},{s.Marker.Y:0} width {s.Marker.Width:0}" : "none";
            string target0 = $"{to.Area.X:0},{to.Area.Y:0},{to.Area.Width:0},{to.Area.Height:0}";
            _move = move;
            EndMove(true);
            return $"moved {box.Kind} {(under ? "under" : after ? "to the right of" : "to the left of")} {to.Kind} ({target0}): slot {slot}";
        }

        public string TestOwnBox(string kind, string function)
        {
            var box = _boxes.FirstOrDefault(b => b.Tree && b.OwnFrom == null && b.Kind.Contains(kind));
            // "#child": the first call the box's first frame makes that makes calls itself (one level opened).
            var node = function == "#child" && box != null
                ? box.TreeNodes!.Values.FirstOrDefault(n => n.Calls.Count > 0 && box.TreeParent!.TryGetValue(n.Id, out int p) && p == box.Frames[0].Id)
                : box?.TreeNodes?.Values.FirstOrDefault(n => n.Function.Contains(function) && n.Calls.Count > 0);
            if (box == null || node == null)
                return $"own box: no call of {function} in a box of {kind}";
            RowMenuAction(MenuOwn, node, null, box);
            return $"own box: {node.Key}";
        }

        /// <summary>For tests: a double-click on the first row of a function in a kind's box (names containing these).</summary>
        public string TestDoubleClick(string kind, string function) => WithAllDrawn(() =>
        {
            foreach (var box in _boxes.Where(b => !b.Hidden && b.OwnFrom == null && b.Kind.Contains(kind)))
                for (int row = box.Rows.Count - 1; row >= 0; row--)
                    if (RowFunction(box, row)?.Function.Contains(function) == true)
                    {
                        DoubleClickRow(box, row);
                        return "double-clicked " + function;
                    }
            return $"no row of {function} in a box of {kind}";
        });

        /// <summary>For tests: the boxes shown, by their keys.</summary>
        public string TestBoxes => string.Join(", ", _boxes.Where(b => !b.Hidden).Select(b => b.Key).OrderBy(k => k, StringComparer.Ordinal));

        /// <summary>For tests: the threads in each box now, and what its header says of them ("tree:main 2 now, 1 stuck (deadlock)").</summary>
        public string TestHere => string.Join(", ", _boxes.Where(b => !b.Hidden).OrderBy(b => b.Key, StringComparer.Ordinal).Select(b => $"{b.Key} {b.Threads.Count} now{StuckText(b.Ending)}"));

        /// <summary>For tests: how many rows each box shows, and the row selected with the ones before it.</summary>
        public string TestRows => string.Join(", ", _boxes.Where(b => !b.Hidden).OrderBy(b => b.Key, StringComparer.Ordinal).Select(b => $"{b.Key} {b.Rows.Count}")) +
            $"; selected {_selected?.Box} {_selected?.Node}{(Selection is { Shown: false } ? " (not shown)" : "")}; back {string.Join(", ", _back.Select(b => b.Node))}";

        /// <summary>For tests: the boxes' rows ("main, Game::run | Player::run") and the drop bars drawn over a box.</summary>
        public string TestPlaces => string.Join(" | ", _roots.Where(r => r.Original == null && !r.Hidden).GroupBy(r => Math.Round(r.Area.Top)).OrderBy(g => g.Key)
            .Select(g => string.Join(", ", g.OrderBy(r => r.Area.Left).Select(r => ViewText.Short(r.Kind))))) + "; " + DescribeDrops().Trim();

        /// <summary>
        /// For tests: boxes dropped at random places (the same ones each time), each result against what the bar said: beside its
        /// neighbour, or a row of its own between the two rows, and the other boxes in the rows and the order they were in.
        /// </summary>
        public string TestMoves(int count)
        {
            var random = new Random(7);
            List<List<Box>> Rows() => _roots.Where(r => r.Original == null && !r.Hidden).GroupBy(r => Math.Round(r.Area.Top)).OrderBy(g => g.Key)
                .Select(g => g.OrderBy(r => r.Area.Left).ToList()).ToList();
            string Text(IEnumerable<List<Box>> rows) => string.Join(" | ", rows.Select(row => string.Join(", ", row.Select(r => ViewText.Short(r.Kind)))));
            double wide = FitWidth && _scroller != null ? FitRoom() + 1 : double.MaxValue;
            int made = 0, wrong = 0, full = 0;
            var first = new List<string>();
            for (int i = 0; i < count; i++)
            {
                var rows = Rows();
                var all = rows.SelectMany(r => r).ToList();
                var moving = all[random.Next(all.Count)];
                var at = new Point(random.NextDouble() * (all.Max(r => r.Area.Right) + 60), random.NextDouble() * (_size.Height + 60));
                if (SlotAt(at, moving) is not Slot slot)
                    continue;
                string before = Text(rows), where = $"{ViewText.Short(moving.Kind)} {(slot.NewRow ? "new row" : "in row")} {slot.Row} before {ViewText.Short(slot.Before?.Kind ?? "-")} after {ViewText.Short(slot.After?.Kind ?? "-")}";
                // As the bar says it.
                var to = slot.NewRow ? null : rows.First(r => r.Contains(slot.After ?? slot.Before!));
                var next = slot.NewRow && slot.Before != null ? rows.First(r => r.Contains(slot.Before)) : null;
                foreach (var r in rows)
                    r.Remove(moving);
                if (to != null)
                    to.Insert(slot.Before != null ? to.IndexOf(slot.Before) : to.Count, moving);
                else
                    rows.Insert(next != null ? rows.IndexOf(next) : rows.Count, new List<Box> { moving });
                rows.RemoveAll(r => r.Count == 0);
                _move = new Move { Box = moving, Root = moving, Outline = new Rect(moving.Area.X + 50, moving.Area.Y + 50, 10, 10), Slot = slot };
                EndMove(true);
                made++;
                if (rows.Any(r => r.Sum(b => b.SubtreeWidth + BoxGap) - BoxGap > wide))
                {
                    full++; // more than fit side by side: it goes on in the next row
                    continue;
                }
                string now = Text(Rows());
                if (now != Text(rows) && ++wrong <= 5)
                    first.Add($"[{before}] {where}: [{now}], not [{Text(rows)}]");
            }
            return $"{made} moves, {full} into a full row, {wrong} wrong {string.Join("; ", first)}";
        }

        /// <summary>For tests: the search's match shown: its box and function ("" without one).</summary>
        public string TestMatch => _matchAt < _matches.Count ? $"{_matches[_matchAt].Box.Key}: {RowFunction(_matches[_matchAt].Box, _matches[_matchAt].Row)?.Function}" : "";

        /// <summary>For tests: how often a function is called in the boxes shown, also in folded rows ("Tally::add ×2").</summary>
        public int TestCount(string function) => _boxes.Where(b => !b.Hidden).Sum(b => (b.AllRows ?? b.Rows).Count(r => r.Leaf is Leaf l && l.Chain.Concat(new[] { l.Node }).Any(n => n.Function.Contains(function))));

        /// <summary>For tests: a row menu item ("+", "−", "⊞", "⊟", "hide everywhere", ...) on the first row of a function in a
        /// kind's box (names containing these); what it did.</summary>
        public string TestRowMenu(string kind, string function, string item) => WithAllDrawn(() => TestRowMenuNow(kind, function, item));

        string TestRowMenuNow(string kind, string function, string item)
        {
            // "#scan": every row's menu items, what lies under them (a name or chip of another row must not take
            // the click).
            if (function == "#scan")
            {
                int rows = 0, over = 0;
                string? example = null;
                foreach (var r in _rowMenus.Where(r => r.Box.Kind.Contains(kind)))
                {
                    rows++;
                    foreach (var m in r.Menu.Value)
                    {
                        var c = new Point(m.Area.X + m.Area.Width / 2, m.Area.Y + m.Area.Height / 2);
                        var name = _nameAreas.FirstOrDefault(n => n.Area.Contains(c) && !ReferenceEquals(n.Node, r.Node));
                        bool chip = _linkChips.Any(x => x.Area.Contains(c)) || _linksInChips.Any(x => x.Area.Contains(c)) || _deeperChips.Any(x => x.Contains(c));
                        if (name.Node == null && !chip)
                            continue;
                        over++;
                        example ??= $"\"{m.Text}\" of {r.Node.Function} over {(name.Node != null ? "the name " + name.Node.Function : "a chip")}";
                    }
                }
                return $"menu scan: {rows} rows, {over} items over a name or chip of another row{(example != null ? "; e.g. " + example : "")}";
            }
            var row = _rowMenus.FirstOrDefault(r => r.Box.Kind.Contains(kind) && r.Box.OwnFrom == null && r.Node.Function.Contains(function));
            if (row.Node == null)
                return $"menu: no row of {function} in a box of {kind}";
            item = item.Replace('_', ' '); // "hide_everywhere": the steps are split at spaces
            var entry = row.Menu.Value.FirstOrDefault(m => m.Text == item ||item == "⊞" && m.Text == "⊟" || item == "⊟" && m.Text == "⊞");
            if (entry.Text == null)
                return $"menu: no {item} at {row.Node.Function}";
            // As the mouse: onto the row (its menu shows), down to the item, released there: what else is under it (a name,
            // a chip of the rows below) took the click before the menu.
            var at = new Point(entry.Area.X + entry.Area.Width / 2, entry.Area.Y + entry.Area.Height / 2);
            var under = _nameAreas.Where(a => a.Area.Contains(at)).Select(a => "name " + a.Node.Function)
                .Concat(_linkChips.Where(c => c.Area.Contains(at)).Select(c => "link chip"))
                .Concat(_linksInChips.Where(c => c.Area.Contains(at)).Select(c => "links chip"))
                .Concat(_deeperChips.Where(c => c.Contains(at)).Select(c => "record deeper")).ToList();
            // No menu under the mouse any more: its command as the row's menu does it.
            RowMenuAction(entry.Action, row.Node, row.Source, row.Box, row.Toggle);
            return $"menu: {entry.Text} ({(entry.Action == MenuNone ? "grey" : "done")}) at {row.Node.Function}";
        }

        /// <summary>For tests: a click on the × of a kind's box (own: of its own box).</summary>
        // For tests: the middle button pressed and released on a box's header, or on a function in it (OnMouseDown, OnMouseUp).
        string TestMiddleClose(string kind, bool row = false)
        {
            var close = _closeButtons.FirstOrDefault(c => c.Box.OwnFrom == null && c.Box.Kind.Contains(kind));
            if (close.Box == null)
                return $"middle: no box of {kind}";
            var at = new Point(close.Box.Area.X + close.Box.Area.Width / 2, row ? FramesTop(close.Box) + RowHeight / 2 : close.Box.Area.Y + 8);
            _middleDownAt = at;
            MiddleUp(at);
            return $"middle-clicked {close.Box.Key}{(row ? ", a function" : "")}";
        }

        public string TestCloseBox(string kind, bool own = false)
        {
            var close = _closeButtons.FirstOrDefault(c => (c.Box.OwnFrom != null) == own && c.Box.Kind.Contains(kind));
            if (close.Box == null)
                return $"close: no box of {kind}";
            return ClickAt(close.Area, close.Box.Key);
        }

        string ClickAt(Rect button, string key)
        {
            var at = new Point(button.X + button.Width / 2, button.Y + button.Height / 2);
            Click(at, new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            return $"closed {key}";
        }

        /// <summary>Open every level in one box and its continuations, or the whole workspace.</summary>
        public void ExpandAllIn(string? boxKey = null) => SetBoxesExpanded(boxKey, true);

        /// <summary>Fold the same boxes as their double chevrons, in one layout pass.</summary>
        public void CollapseAllIn(string? boxKey = null) => SetBoxesExpanded(boxKey, false);

        void SetBoxesExpanded(string? boxKey, bool expand)
        {
            // A whole-tree operation supersedes earlier single-level steps.
            if (boxKey == null)
                _levelSteps.Clear();
            foreach (var b in _boxes)
            {
                if (boxKey != null && b.Key != boxKey && b.Root?.Key != boxKey)
                    continue;
                if (boxKey != null)
                    _levelSteps.Remove(b.Key);
                if (expand)
                {
                    _expanded.UnionWith(b.Foldable);
                    foreach (var key in b.FrameFoldable)
                    {
                        (_chainKeys.Contains(key) ? _openedChains : _openedFrames).Add(key);
                        _foldedFrames.Remove(key);
                    }
                }
                else
                {
                    _expanded.ExceptWith(b.Foldable);
                    _openedChains.ExceptWith(b.FrameFoldable);
                    _openedFrames.ExceptWith(b.FrameFoldable);
                }
            }
            Layout();
            Relayout();
        }

        /// <summary>Calls were opened or folded (by a row, a box or the page).</summary>
        public event EventHandler? ExpandedChanged;

        // Per box of the start size: the height of its rows' area it had (it does not get lower with the updates, only after
        // the user opened or folded calls).
        readonly Dictionary<string, double> _heightKept = new Dictionary<string, double>(StringComparer.Ordinal);
        // The folds when the heights were kept: changed (calls opened or folded), the heights are the rows' again. Checked in
        // Layout (ExpandedChanged came after the layout in places: a folded box kept its blank area).
        (int, int, int, int, bool, int) _foldsKept;

        /// <summary>All folded calls opened, in all boxes (or one box): opened rows can have more.</summary>
        /// <summary>One level more of all boxes (or one box): every folded row shown opens ([+] and folded frames).</summary>
        public void ExpandLevel(string? box = null)
        {
            var opened = new List<string>();
            foreach (var b in _boxes.Where(b => !b.Hidden && (box == null || b.Key == box)))
                for (int r = 0; r < b.Toggle.Length; r++)
                    if (b.Toggle[r] == 1)
                    {
                        string key = b.ToggleKey[r];
                        if (SetOpen(key, true))
                            opened.Add(key);
                    }
            // Exactly one level: the chains it shows are folded (until opened), so a row shows one level more.
            Layout();
            if (opened.Count > 0)
            {
                if (!_levelSteps.TryGetValue(box ?? "", out var steps))
                    _levelSteps[box ?? ""] = steps = new Stack<List<string>>();
                steps.Push(opened);
            }
            Relayout();
            ExpandedChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>One level less: in each box (or one box) its deepest opened calls folded again; with none left, its
        /// deepest open frames (down to its first row, as at the start of a folded box).</summary>
        public void CollapseLevel(string? box = null)
        {
            if (box != null && _stubOpen.Contains(box) && _boxes.FirstOrDefault(x => x.Key == box) is Box whole && !whole.Toggle.Any(t => t == 2 || t == 3))
            {
                _stubOpen.Remove(box);
                Layout();
                Relayout();
                return;
            }
            // The last step forward (of the page, or of the box) undone: what it opened folded again.
            if (_levelSteps.TryGetValue(box ?? "", out var steps) && steps.Count > 0)
            {
                foreach (var key in steps.Pop())
                    SetOpen(key, false);
                Layout();
                Relayout();
                ExpandedChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
            // Opened calls first, in every box that has some (the others stay as they are: a step back undoes the last
            // step forward); frames only when no box (of the page, or the one box) has opened calls left.
            var boxes = _boxes.Where(b => !b.Hidden && (box == null || b.Key == box)).ToList();
            int fold = boxes.Any(b => b.Toggle.Any(t => t == 2)) ? 2 : 3;
            foreach (var b in boxes)
            {
                var rows = Enumerable.Range(0, b.Toggle.Length).Where(r => b.Toggle[r] == fold).ToList();
                if (rows.Count == 0)
                    continue;
                int deepest = rows.Max(r => r < b.Nest.Length ? b.Nest[r] : 0);
                foreach (int r in rows.Where(r => (r < b.Nest.Length ? b.Nest[r] : 0) == deepest))
                    SetOpen(b.ToggleKey[r], false);
            }
            Layout();
            Relayout();
            ExpandedChanged?.Invoke(this, EventArgs.Empty);
        }

        // The steps forward of Expand level, per box ("": the page's): what each opened, for the step back.
        /// <summary>Whether ExpandLevel or CollapseLevel for all boxes would change anything (as the box headers' own buttons).</summary>
        public bool CanExpandLevel => _boxes.Any(b => !b.Hidden && Array.IndexOf(b.Toggle, 1) >= 0);
        public bool CanCollapseLevel => _boxes.Any(b => !b.Hidden && (Array.IndexOf(b.Toggle, 2) >= 0 || Array.IndexOf(b.Toggle, 3) >= 0));

        readonly Dictionary<string, Stack<List<string>>> _levelSteps = new Dictionary<string, Stack<List<string>>>();

        Brush? _veil;
        Color _veilOf;
        // The page's colour at 1 - Faded: over a box drawn whole it looks as the box at Faded opacity (per theme).
        Brush Veil()
        {
            var color = (Background as SolidColorBrush)?.Color ?? Colors.White;
            if (_veil == null || _veilOf != color)
            {
                _veil = Freeze(new SolidColorBrush(color) { Opacity = 1 - Faded });
                _veilOf = color;
            }
            return _veil;
        }

        /// <summary>A box without a thread for this long (and all boxes below it) is left out of its parent's tree.</summary>
        public const double IdleSeconds = 30;
        // The boxes whose idle boxes are shown (their chip opened), by key.
        readonly HashSet<string> _idleOpen = new HashSet<string>(StringComparer.Ordinal);
        readonly List<(Rect Area, string Box)> _idleChips = new List<(Rect, string)>();
        bool _showIdle;

        /// <summary>All boxes shown, also the idle ones (the toolbar's Show idle boxes).</summary>
        public bool ShowIdle
        {
            get => _showIdle;
            set
            {
                if (_showIdle == value)
                    return;
                _showIdle = value;
                Layout();
                Relayout();
            }
        }

        /// <summary>Boxes left out as idle now (on the chips).</summary>
        public int IdleFolded => ShowIdle ? 0 : _boxes.Where(b => !b.Hidden && !_idleOpen.Contains(b.Key)).Sum(b => b.IdleCount);

        // ---- Cards and paths: a tree of CardBoxes boxes and more starts as its root alone, a card that lists
        // where its threads are now; shown, the boxes threads only pass through are one line each. MariaDB after a load
        // had 77 boxes, threads in 10 of them, none below the trees' second level.
        public const int CardBoxes = 6;
        /// <summary>For tests: no cards, every tree shown (its path boxes as lines).</summary>
        public bool OpenTrees { get; set; }
        readonly HashSet<string> _idleRootsOpen = new HashSet<string>(StringComparer.Ordinal); // groups whose idle trees are shown
        readonly Dictionary<string, int> _idleRootCount = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly Dictionary<string, int> _idleRootThreads = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly Dictionary<string, double> _groupChipLeft = new Dictionary<string, double>(StringComparer.Ordinal);
        readonly List<(Rect Area, string Group)> _idleRootChips = new List<(Rect, string)>();
        readonly HashSet<string> _treeOpened = new HashSet<string>(StringComparer.Ordinal); // roots whose tree the user showed
        readonly HashSet<string> _treeFolded = new HashSet<string>(StringComparer.Ordinal); // roots that are cards (once big enough, or folded by the user)
        readonly HashSet<string> _stubOpen = new HashSet<string>(StringComparer.Ordinal);   // boxes shown whole from their "⋯" line
        readonly Dictionary<string, DateTime> _lastEnding = new Dictionary<string, DateTime>(StringComparer.Ordinal); // per box: when a thread was last at its frames
        readonly List<(Rect Area, string Box)> _cardChips = new List<(Rect, string)>();

        bool IsCard(Box root)
        {
            if (ShowIdle || OpenTrees || _treeOpened.Contains(root.Key))
                return false;
            if (root.TreeBoxes >= CardBoxes)
                _treeFolded.Add(root.Key); // stays one, also when its tree gets smaller
            return _treeFolded.Contains(root.Key) && root.TreeBoxes > 0;
        }

        bool HasChips(Box b) => !ShowIdle && (b.CardBelow > 0 || b.IdleCount > 0 || b.Root == b && b.TreeBoxes >= CardBoxes);

        // A card's lines: per box below it (and itself) with threads at its frames now, how many and where
        // ("8 in mysql_insert › WaitOnAddress", "⏳ 40 ms"); the most threads first, at most six.
        List<(string Text, string Right, int State)> NowLines(Box root)
        {
            var lines = new List<(string Text, string Right, int State, int Count)>();
            void Visit(Box x)
            {
                foreach (var where in x.Ending.GroupBy(t => t.Status.WaitingNode != 0 ? t.Status.WaitingIn ?? "" : ""))
                {
                    var threads = where.ToList();
                    string place = x.Frames.Count > 0 ? FrameName(x.Frames[0]) : ViewText.Short(x.Kind);
                    bool waits = threads[0].Status.WaitingNode != 0;
                    string at = waits && where.Key.Length > 0 && ViewText.Short(where.Key) != place ? " › " + ViewText.Short(where.Key) : "";
                    double longest = threads.Max(t => t.Status.WaitingSince is DateTime since ? (ViewClock.Now - since).TotalMilliseconds : 0);
                    int state = threads.Any(t => t.Status.Stuck) ? 2 : threads.Any(t => t.Status.Overdue) ? 1 : 0;
                    lines.Add(($"{threads.Count} in {place}{at}", waits ? "⏳ " + Elapsed(longest) : "running", state, threads.Count));
                }
                if (x.Outside is { Count: > 0 } outside)
                    lines.Add(($"{outside.Count} between calls", "", 0, outside.Count));
                foreach (var c in x.AllChildren ?? x.Children)
                    Visit(c);
            }
            Visit(root);
            var shown = lines.OrderByDescending(l => l.State).ThenByDescending(l => l.Count).Take(6).Select(l => (l.Text, l.Right, l.State)).ToList();
            if (lines.Count > shown.Count)
                shown.Add(($"… {lines.Count - shown.Count} more places", "", 0));
            return shown;
        }

        // Idle: no thread there for IdleSeconds, or its threads only wait: no call made in it for IdleSeconds (MariaDB
        // with one insert every 5 s: 11 of 12 boxes were background threads asleep in the same wait for a minute).
        // Not a box with a stuck thread.
        bool IdleBox(Box b) => b.Threads.Count == 0 ? (DateTime.Now - b.LastSeen).TotalSeconds >= IdleSeconds
            : !b.Threads.Any(t => t.Status.Stuck) && SinceLastCallMs(b) >= IdleSeconds * 1000;
        bool IdleTree(Box b) => IdleBox(b) && (b.AllChildren ?? b.Children).All(IdleTree);

        // The time since the last call of any of its rows (also the folded ones); none called since the attach: infinite.
        double SinceLastCallMs(Box b)
        {
            double least = double.PositiveInfinity;
            foreach (var (index, leaf) in b.AllRows ?? b.Rows)
            {
                double ago = Current(b, leaf?.Node ?? b.Frames[index]).LastAgoMs;
                if (!double.IsNaN(ago) && ago < least)
                    least = ago;
            }
            return least;
        }

        static int WaitingIn(Box b) => b.Ending.Count + (b.Outside?.Count ?? 0) + (b.AllChildren ?? b.Children).Sum(WaitingIn);
        static int CountBoxes(Box b) => 1 + (b.AllChildren ?? b.Children).Sum(CountBoxes);

        const int ExpandAllRows = 40; // about a screen
        public void ExpandAll(string? box = null)
        {
            int folded = _foldedFrames.Count;
            if (box == null)
                _foldedFrames.Clear();
            else
                _foldedFrames.RemoveWhere(k => k.StartsWith(box + "|", StringComparison.Ordinal));
            if (_foldedFrames.Count != folded)
                Layout(); // the folds cleared folded away (a box kept from the last page had them)
            // One box (its ⊞): all its calls. All boxes: a level at a time, a box kept at the last level that
            // left it at most ExpandAllRows rows (MariaDB's main: 297 rows, 6,500 px, of its start-up done long ago);
            // its rows still open with their [+], all of it with its ⊞.
            for (int round = 0; round < 30; round++)
            {
                var opened = new Dictionary<string, List<string>>();
                foreach (var b in _boxes.Where(b => box == null || b.Key == box))
                {
                    var keys = new List<string>();
                    if (box != null)
                        keys.AddRange(b.Foldable.Concat(b.FrameFoldable).Where(k => !IsOpen(k)));
                    else
                    {
                        // From the top, the folded rows whose calls still fit.
                        int room = ExpandAllRows - b.Rows.Count;
                        for (int r = 0; r < b.Toggle.Length; r++)
                            if (b.Toggle[r] == 1 && r < b.OpenAdds.Length && b.OpenAdds[r] <= room && !IsOpen(b.ToggleKey[r]))
                            {
                                keys.Add(b.ToggleKey[r]);
                                room -= b.OpenAdds[r];
                            }
                    }
                    if (keys.Count == 0)
                        continue;
                    foreach (var k in keys)
                        SetOpen(k, true);
                    opened[b.Key] = keys;
                }
                if (opened.Count == 0)
                    break;
                Layout();
            }
            Relayout();
        }

        /// <summary>All calls folded again, in all boxes (or one box).</summary>
        public void CollapseAll(string? box = null)
        {
            _levelSteps.Clear();
            if (box == null)
            {
                // The page: every box folded to its first row, as a box's own button does (it only
                // folded the functions with several calls again: a box of a chain of calls stayed open).
                _expanded.Clear();
                _openedChains.Clear();
                _openedFrames.Clear();
                foreach (var b in _boxes)
                    _foldedFrames.UnionWith(b.FrameFoldable.Where(k => !_chainKeys.Contains(k)));
            }
            else
            {
                // A box: all its rows folded, the ones open until folded too.
                _expanded.RemoveWhere(k => k.StartsWith(box + "|", StringComparison.Ordinal));
                _openedChains.RemoveWhere(k => k.StartsWith(box + "|", StringComparison.Ordinal));
                _openedFrames.RemoveWhere(k => k.StartsWith(box + "|", StringComparison.Ordinal));
                foreach (var b in _boxes.Where(b => b.Key == box))
                    _foldedFrames.UnionWith(b.FrameFoldable.Where(k => !_chainKeys.Contains(k)));
            }
            Layout();
            Relayout();
        }

        void Relayout()
        {
            ExpandedChanged?.Invoke(this, EventArgs.Empty);
            InvalidateMeasure();
            InvalidateVisual();
            Replay();
        }

        /// <summary>A function's name was clicked: to open where it is in the source.</summary>
        public event Action<CallTreeNode>? SourceRequested;

        // The names of functions with a source on the page (a click opens it), and the one under the mouse.
        readonly List<(Rect Area, CallTreeNode Node)> _nameAreas = new List<(Rect, CallTreeNode)>();

        // ---- The row menu (under the mouse, at the row's right end)
        // The text and its measured position also let the selection layer highlight just the name
        // without redrawing the page or measuring every row again on a click.
        readonly List<(Rect Row, CallTreeNode Node, CallTreeNode? Source, Box Box,
            Lazy<List<(Rect Area, string Text, int Action)>> Menu, string? Toggle, Drawing Label, double NameX, double NameWidth)> _rowMenus = new();
        Rect? _hoverRow;
        int _hoverMenuItem = -1;
        string? _hoverIo; // the box whose ⇄ the mouse is on
        // The row whose menu shows: the row under the mouse after MenuDelay (not at once, as the mouse
        // passes over the rows). Its items are clicked only while it shows.
        Rect? _menuRow;
        System.Windows.Threading.DispatcherTimer? _menuTimer;
        static readonly TimeSpan MenuDelay = TimeSpan.FromMilliseconds(300);

        void WaitForMenu()
        {
            if (_menuTimer == null)
            {
                _menuTimer = new System.Windows.Threading.DispatcherTimer { Interval = MenuDelay };
                _menuTimer.Tick += (s, e) => ShowMenuNow();
            }
            _menuTimer.Stop();
            _menuTimer.Start();
        }

        // The delay over: the hovered row's menu shows (and what is under the mouse in it hovered).
        void ShowMenuNow()
        {
            _menuTimer?.Stop();
            if (_hoverRow is not Rect row || _menuRow == row)
                return;
            _menuRow = row;
            DrawHover();
            if (IsMouseOver)
                Hover(Mouse.GetPosition(this));
        }

        // The mouse off the row whose menu shows (and off the menu): it goes after MenuHideDelay, the mouse may come back
        // (it went at once when the mouse left the name on its way to the menu).
        static readonly TimeSpan MenuHideDelay = TimeSpan.FromMilliseconds(600);
        System.Windows.Threading.DispatcherTimer? _menuHideTimer;

        void WaitToHideMenu()
        {
            if (_menuHideTimer == null)
            {
                _menuHideTimer = new System.Windows.Threading.DispatcherTimer { Interval = MenuHideDelay };
                _menuHideTimer.Tick += (s, e) =>
                {
                    _menuHideTimer.Stop();
                    if (_menuRow == null || _hoverRow == _menuRow)
                        return;
                    _menuRow = null;
                    _hoverMenuItem = -1;
                    DrawHover();
                    if (_hoverRow != null)
                        WaitForMenu(); // the row under the mouse now: its menu after the delay
                };
            }
            if (!_menuHideTimer.IsEnabled)
                _menuHideTimer.Start();
        }

        void HideMenu()
        {
            _menuTimer?.Stop();
            _menuHideTimer?.Stop();
            _hoverRow = null;
            _hoverMenuItem = -1;
            if (_menuRow != null)
            {
                _menuRow = null;
                DrawHover();
            }
        }
        // Functions hidden everywhere (the row menu), and the calls opened in boxes of their own.
        // By what all copies of one function share (SourceIdentity; its address when that is not known): its name then, its address.
        readonly Dictionary<string, (string Name, ulong Id)> _hiddenFunctions = new Dictionary<string, (string, ulong)>(StringComparer.Ordinal);
        // The calls with a box of their own: the call by its kind and path; Thread: for that thread's calls only (0: all others').
        readonly List<(string Kind, string Key, uint Thread)> _ownBoxes = new List<(string, string, uint)>();
        static string OwnKey(string kind, string key, uint thread = 0) => "own:" + (thread != 0 ? ThreadCallTree.SplitName(kind, thread) : kind) + "|" + key;

        /// <summary>Functions hidden everywhere (the row menu), by identity with their name; listed in the Libraries pane,
        /// where checking one shows it again.</summary>
        public IEnumerable<(string Identity, string Name)> HiddenFunctions => _hiddenFunctions.Select(f => (f.Key, f.Value.Name));
        // Hidden as the function it is in the source, wherever it is called. By its name it hid other functions of that name;
        // by its address alone its copies stayed: a template's other instances, an inline function in another DLL.
        bool IsHiddenFunction(CallTreeNode n)
        {
            if (HiddenCount == 0 || n.FunctionId == 0)
                return false;
            if (_hiddenClasses.Count > 0 && n.Class.Length > 0 && _hiddenClasses.Contains(n.Class))
                return true;
            if (_hiddenFunctions.Count > 0 && n.SourceIdentity.Length > 0 && _hiddenFunctions.ContainsKey(n.SourceIdentity))
                return true;
            foreach (var hidden in _hiddenFunctions) // hidden before its symbols were loaded
                if (hidden.Value.Id == n.FunctionId)
                    return true;
            return false;
        }
        // Classes hidden everywhere (FunctionInfo.Class): all their methods, also those called for the first time later.
        readonly HashSet<string> _hiddenClasses = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>The classes hidden everywhere (FunctionInfo.Class).</summary>
        public IEnumerable<string> HiddenClasses => _hiddenClasses;
        /// <summary>The functions and classes hidden everywhere.</summary>
        public int HiddenCount => _hiddenFunctions.Count + _hiddenClasses.Count;
        void HideClass(string name)
        {
            _hiddenClasses.Add(name);
            Status?.Invoke($"Class {ViewText.Short(FunctionInfo.ClassName(name))} hidden everywhere (checked again in the Libraries pane: shown).");
            Rebuild();
            HiddenFunctionsChanged?.Invoke();
        }
        /// <summary>A class hidden everywhere shown again.</summary>
        public void ShowClass(string name)
        {
            if (!_hiddenClasses.Remove(name))
                return;
            Rebuild();
            HiddenFunctionsChanged?.Invoke();
        }
        void HideFunction(CallTreeNode n)
        {
            if (n.FunctionId != 0)
                _hiddenFunctions[n.SourceIdentity.Length > 0 ? n.SourceIdentity : "address|" + n.FunctionId.ToString("X")] = (n.Function, n.FunctionId);
        }
        /// <summary>A function's name as the rows show it (without namespaces and arguments).</summary>
        public static string ShortName(string function) => ViewText.Short(function);
        public event Action? HiddenFunctionsChanged;

        /// <summary>A function hidden everywhere shown again.</summary>
        public void ShowFunction(string function)
        {
            if (!_hiddenFunctions.Remove(function))
                return;
            Rebuild();
            HiddenFunctionsChanged?.Invoke();
        }

        const int MenuHide = 0, MenuOwn = 1, MenuSource = 2, MenuOpen = 3, MenuFold = 4, MenuOpenAll = 5, MenuFoldAll = 6, MenuNone = -1;
        static Brush MenuFill => Theme.Brush("Panel");
        static Pen MenuPen => Theme.Pen("FieldLine", 1);
        static Brush MenuHotFill => Theme.Brush("Hover");

        // A row with a [+] / [−] (toggle: its key): + − ⊞ as in the box's header, for the row and what is below it (always all
        // three, grey when there is nothing to do). "+": the row opened, else one level more below it; "−": the
        // deepest opened level below it folded, the row itself last; ⊞ all below it opened, ⊟ (all open) all folded.
        List<(Rect Area, string Text, int Action)> RowMenu(Rect row, double left, bool source, bool own, string? toggle, Box box, double dpi)
        {
            var items = new List<(string Text, int Action)>();
            if (toggle != null)
            {
                // Only an open row needs what is below it (a folded one: + and ⊞, never ⊟): Godot's main thread folded at
                // its first row has 130,000 rows below it, their keys made at each layout's first redraw.
                bool open = IsOpen(toggle), allOpen = open && KeysBelow(toggle, box).All(IsOpen);
                bool canOpen = !open || ShownBelow(box, toggle, 1).Count > 0;
                items.Add(("+", canOpen ? MenuOpen : MenuNone));
                items.Add(("−", open ? MenuFold : MenuNone));
                items.Add((allOpen ? "⊟" : "⊞", allOpen ? MenuFoldAll : MenuOpenAll));
            }
            items.Add(("hide everywhere", MenuHide));
            if (own)
                items.Add(("own box", MenuOwn));
            if (source)
                items.Add(("source", MenuSource));
            // Lines: + − ⊞ on the first, then each command on one of its own: narrow, so it fits after the name.
            var result = new List<(Rect, string, int)>();
            var buttons = items.Where(i => i.Action is MenuOpen or MenuFold or MenuOpenAll or MenuFoldAll or MenuNone).ToList();
            var commands = items.Except(buttons).ToList();
            double Width((string Text, int Action) i) => FoldItem(i.Text) is var (_, doubled) ? FoldGlyph.Width(9, doubled) + 12
                : Text(i.Text, Font, 10.5, LinksInBrush, dpi).Width + 12 + (i.Action == MenuSource ? SourceIconRoom : 0);
            double buttonsWidth = buttons.Count == 0 ? 0 : buttons.Sum(Width) + 2 * (buttons.Count - 1);
            double width = Math.Max(buttonsWidth, commands.Count == 0 ? 0 : commands.Max(Width));
            // After the name and the link chips; when that does not fit in the box: at the row's right end, over the count
            // and time columns (they show again when the mouse leaves), never over the chips: then past the box's right edge
            // (pushed left it lay over the chips; below the row the user did not want it).
            double x = left, y = row.Y + 2, height = row.Height - 4;
            if (x + width > row.Right - 6)
                x = Math.Max(left, row.Right - 6 - width);
            if (buttons.Count > 0)
            {
                double bx = x;
                foreach (var b in buttons)
                {
                    result.Add((new Rect(bx, y, Width(b), height), b.Text, b.Action));
                    bx += Width(b) + 2;
                }
                y += height + 2;
            }
            foreach (var c in commands)
            {
                result.Add((new Rect(x, y, width, height), c.Text, c.Action));
                y += height + 2;
            }
            // Past the bottom of its box's rows (a row at a box's bottom): moved up as far as needed (past them it lay over the
            // box's edge and scroll bar, and the mouse on its way there closed it), not above its rows' top.
            double limit = box.Scrolls || box.ScrollsX ? RowsBottom(box) : box.Area.Bottom - 2;
            double over = Math.Min(y - 2 - limit, row.Y + 2 - (FramesTop(box) + 1));
            if (over > 0 && result.Count > 0)
                for (int i = 0; i < result.Count; i++)
                    result[i] = (new Rect(result[i].Item1.X, result[i].Item1.Y - over, result[i].Item1.Width, result[i].Item1.Height), result[i].Item2, result[i].Item3);
            return result;
        }

        // A row menu's area for the hover: its items with the gaps between them and its frame, and down from its row when it
        // is below it.
        static Rect MenuBounds(List<(Rect Area, string Text, int Action)> menu, Rect row)
        {
            if (menu.Count == 0)
                return Rect.Empty;
            var all = menu[0].Area;
            foreach (var m in menu)
                all.Union(m.Area);
            all.Inflate(4, 2);
            all.Union(new Point(all.Left, row.Top)); // from its row down
            return all;
        }

        // The rows shown in a box below a row with a [+] / [−] (its key) whose toggle is this (1 folded, else open: 2 or 3).
        static List<int> ShownBelow(Box box, string toggle, int state, HashSet<string> below)
        {
            var rows = new List<int>();
            for (int r = 0; r < box.Toggle.Length; r++)
                if (box.Toggle[r] != 0 && below.Contains(box.ToggleKey[r]) && (state == 1 ? box.Toggle[r] == 1 : box.Toggle[r] != 1))
                    rows.Add(r);
            return rows;
        }

        List<int> ShownBelow(Box box, string toggle, int state) => ShownBelow(box, toggle, state, KeySetBelow(toggle, box).Set);

        // The row menu's fold items (named "+", "−", "⊞", "⊟" for the checks' --test-menu): drawn as v, >, two v, two >.
        const double SourceIconRoom = 16;

        static (bool Open, bool Doubled)? FoldItem(string text) => text switch
        {
            "+" => (true, false),
            "−" => (false, false),
            "⊞" => (true, true),
            "⊟" => (false, true),
            _ => null,
        };

        const double HeaderGlyph = 10; // the fold buttons in a box's header

        void DrawRowMenu(DrawingContext d, List<(Rect Area, string Text, int Action)> menu, double dpi)
        {
            if (menu.Count == 0)
                return;
            var all = menu[0].Area; // the frame around all its lines
            foreach (var m in menu)
                all.Union(m.Area);
            all.Inflate(3, 1);
            // Framed as the boxes are: their pen, on whole pixels as theirs (on half pixels the line was a
            // crisp 1 px, thinner than theirs).
            all = new Rect(Math.Round(all.X), Math.Round(all.Y), Math.Round(all.Width), Math.Round(all.Height));
            d.DrawRoundedRectangle(MenuFill, BoxPen, all, 3, 3);
            for (int i = 0; i < menu.Count; i++)
            {
                var (area, text, action) = menu[i];
                if (i == _hoverMenuItem && action != MenuNone)
                    d.DrawRoundedRectangle(MenuHotFill, null, area, 2, 2);
                var brush = action == MenuNone ? DimTextBrush : LinksInBrush;
                if (FoldItem(text) is var (open, doubled))
                {
                    FoldGlyph.Draw(d, area, open, brush, 9, doubled);
                    continue;
                }
                var t = Text(text, Font, 10.5, brush, dpi);
                double tx = area.X + 6;
                if (action == MenuSource) // { } before it, as all "open the source" buttons
                {
                    AppIcon.Draw(d, "Source", new Point(tx, area.Y + (area.Height - 12) / 2), 12, brush);
                    tx += SourceIconRoom;
                }
                d.DrawText(t, new Point(tx, area.Y + (area.Height - t.Height) / 2));
            }
        }

        void RowMenuAction(int action, CallTreeNode node, CallTreeNode? source, Box box, string? toggle = null)
        {
            switch (action)
            {
                case MenuNone:
                    return; // grey: nothing to do
                case MenuOpen:
                case MenuFold:
                case MenuOpenAll:
                case MenuFoldAll:
                    if (toggle == null)
                        return;
                    var below = KeysBelow(toggle, box);
                    if (action == MenuOpen)
                    {
                        // Folded: opened; open: the folded rows shown below it opened (one level, as the header's +).
                        if (!IsOpen(toggle))
                            SetOpen(toggle, true);
                        else
                            foreach (int r in ShownBelow(box, toggle, 1))
                                SetOpen(box.ToggleKey[r], true);
                    }
                    else if (action == MenuFold)
                    {
                        // The deepest opened rows shown below it folded (as the header's −); none: the row itself.
                        var open = ShownBelow(box, toggle, 2);
                        if (open.Count == 0)
                        {
                            SetOpen(toggle, false);
                            foreach (var key in below)
                                SetOpen(key, false);
                        }
                        else
                        {
                            int deepest = open.Max(r => r < box.Nest.Length ? box.Nest[r] : 0);
                            foreach (int r in open.Where(r => (r < box.Nest.Length ? box.Nest[r] : 0) == deepest))
                                SetOpen(box.ToggleKey[r], false);
                        }
                    }
                    else
                    {
                        // ⊞: it and every fold below it opened; ⊟ (all were open): all folded.
                        bool openAll = action == MenuOpenAll;
                        SetOpen(toggle, openAll);
                        foreach (var key in below)
                            SetOpen(key, openAll);
                    }
                    ExpandedChanged?.Invoke(this, EventArgs.Empty);
                    using (Perf.Time("click: Layout()"))
                        Layout();
                    InvalidateMeasure();
                    InvalidateVisual();
                    Replay();
                    return;
                case MenuHide:
                    HideFunction(node);
                    Status?.Invoke($"{ViewText.Short(node.Function)} hidden everywhere (checked again in the Libraries pane: shown).");
                    Rebuild();
                    HiddenFunctionsChanged?.Invoke();
                    break;
                case MenuOwn:
                    TraceOwn($"own box: {node.Key} in box {box.Key}, kind {box.Kind}");
                    if (!_ownBoxes.Contains((box.Kind, node.Key, 0u)))
                        _ownBoxes.Add((box.Kind, node.Key, 0));
                    Rebuild();
                    string ownKey = OwnKey(box.Kind, node.Key);
                    if (_boxes.FirstOrDefault(b => !b.Hidden && b.Key == ownKey) is Box own)
                    {
                        SelectBox(own);
                        ShowSelected();
                    }
                    else
                        Status?.Invoke("This call is no longer available for an own box.");
                    break;
                case MenuSource:
                    if (source != null)
                        SourceRequested?.Invoke(source);
                    break;
            }
        }
        Rect? _hoverName;
        static Pen LinkPen => Theme.Cached("ParallelStacksView.LinkPen", () => Freeze(new Pen(Freeze(new SolidColorBrush(Theme.C(0x1F, 0x5F, 0xBF))), 1)));

        // A click: pressed and released (near) the same place; the action on the release (all clicks so).
        Point _downAt;
        bool _jumped; // the last click was on a link to another thread
        bool _downArmed;
        // The middle button on a box's header: closed, as by its × (as a tab in a browser). Not on a function in the box.
        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.ChangedButton == MouseButton.Middle)
            {
                _middleDownAt = e.GetPosition(this);
                e.Handled = true;
            }
        }
        Point? _middleDownAt;

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.ChangedButton != MouseButton.Middle || _middleDownAt == null)
                return;
            MiddleUp(e.GetPosition(this));
            e.Handled = true;
        }

        void MiddleUp(Point up)
        {
            if (_middleDownAt is not Point down)
                return;
            _middleDownAt = null;
            static bool OnHeader(Box b, Point p) => b.Area.Contains(p) && p.Y < b.Area.Top + HeaderHeight;
            var box = _closeButtons.Select(c => c.Box).LastOrDefault(b => b.Area.Contains(up) && b.Area.Contains(down));
            if (box != null && !(OnHeader(box, up) && OnHeader(box, down)))
                box = null;
            if (box != null)
            {
                CloseBox(box);
                InvalidateVisual();
            }
        }

        // On the shown row menu (its items and the gaps between them): it is drawn over everything, a box's edge too.
        bool OnShownMenu(Point p) => _menuRow is Rect h && _rowMenus.Any(r => r.Row == h && MenuBounds(r.Menu.Value, r.Row).Contains(p));

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            // Not on the shown row menu: at a box's right end or bottom it lies over the box's edge, and a click on "own box"
            // there began a resize and closed the menu (WinMain's box, main's "own box" did nothing).
            if (!OnShownMenu(e.GetPosition(this)) && EdgeAt(e.GetPosition(this)) is { } edge)
            {
                if (e.ClickCount == 2)
                {
                    // A double-click on the edge: its own size again.
                    if (_boxSize.Remove(edge.Box.Key))
                        LayoutAgain();
                }
                else
                {
                    _resize = StartResize(edge.Box, edge.Mode, e.GetPosition(this));
                    HideMenu();
                    CaptureMouse();
                }
                e.Handled = true;
                return;
            }
            Focus(); // the keys to the selected row
            // The second press of a double-click on a link: the first one jumped, another row is under the mouse now.
            if (e.ClickCount == 2 && _jumped)
            {
                e.Handled = true;
                return;
            }
            _jumped = false;
            if (e.ClickCount == 2 && RowAt(e.GetPosition(this)) is (Box dbox, int drow) && !_toggles.Any(t => t.Area.Contains(e.GetPosition(this)))
                && !_linkChips.Any(c => c.Area.Contains(e.GetPosition(this))))
            {
                DoubleClickRow(dbox, drow);
                _downArmed = false;
                e.Handled = true;
                return;
            }
            _downAt = e.GetPosition(this);
            _downArmed = true;
            DrawHover();
            e.Handled = true;
        }

        // A double-click on a row: its own box (the first click selected it; F12 and Enter open its source).
        void DoubleClickRow(Box box, int row)
        {
            Select(box, row, history: false);
            if (!Do(RowCommand.OwnBox) && RowFunction(box, row) is CallTreeNode node)
                Status?.Invoke(box.Rows[row].Leaf == null ? $"{ViewText.Short(node.Function)} is this box's first function: it has its box."
                    : node.Os != OsKind.None ? $"{node.Function} is a Windows call: no box of its own. F12: the function that makes it."
                    : $"{ViewText.Short(node.Function)} calls nothing that is shown: no box of its own. F12: its source.");
        }

        void Click(Point pos, MouseButtonEventArgs e)
        {
            // The hovered row's menu first: it is drawn over everything, its lines over the rows below and their names and
            // chips. Checked after those, a click on "own box" over the next row's name opened that function's source, and
            // no box came (a large program). As Hover.
            // A group's chip of idle trees: shown, or hidden again.
            var idleTreesChip = _idleRootChips.FirstOrDefault(c => c.Area.Contains(pos));
            if (idleTreesChip.Group != null)
            {
                if (!_idleRootsOpen.Remove(idleTreesChip.Group))
                    _idleRootsOpen.Add(idleTreesChip.Group);
                Layout();
                InvalidateMeasure();
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            // A box's ⇄: its endpoints' window (one per box; open already: brought to the front).
            var ioClicked = _ioButtons.FirstOrDefault(c => c.Area.Contains(pos));
            if (ioClicked.Box != null)
            {
                if (SelectedBoxKey != ioClicked.Box.Key)
                    SelectBox(ioClicked.Box);
                OpenEndpoints(ioClicked.Box.Key);
                e.Handled = true;
                return;
            }
            // A box's ×: closed.
            var closing = _closeButtons.FirstOrDefault(c => c.Area.Contains(pos));
            if (closing.Box != null)
            {
                CloseBox(closing.Box);
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            // A card's chip: its tree shown, or folded to the card again.
            var cardChip = _cardChips.FirstOrDefault(c => c.Area.Contains(pos));
            if (cardChip.Box != null)
            {
                if (!_treeOpened.Remove(cardChip.Box))
                {
                    _treeOpened.Add(cardChip.Box);
                    _treeFolded.Remove(cardChip.Box);
                }
                else
                    _treeFolded.Add(cardChip.Box);
                Layout();
                InvalidateMeasure();
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            // A box threads only pass through ("⋯ name"): shown whole (− in its header: one line again).
            if (_boxes.FirstOrDefault(c => !c.Hidden && c.PathStub && c.Area.Contains(pos)) is Box passed)
            {
                _stubOpen.Add(passed.Key);
                Layout();
                InvalidateMeasure();
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            // A chip of idle boxes: they are shown, or hidden again.
            var idleChip = _idleChips.FirstOrDefault(c => c.Area.Contains(pos));
            if (idleChip.Box != null)
            {
                if (!_idleOpen.Remove(idleChip.Box))
                    _idleOpen.Add(idleChip.Box);
                Layout();
                InvalidateMeasure();
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            // A copy of a starter: to the box itself.
            if (_boxes.FirstOrDefault(c => !c.Hidden && c.Original != null && c.Area.Contains(pos)) is Box stub && stub.Original is Box target)
            {
                SelectBox(target);
                RevealBox(target);
                _hover = target.Key;
                DrawHover();
                e.Handled = true;
                return;
            }
            // "record deeper": 2 more levels recorded from now on.
            if (_deeperChips.Any(c => c.Contains(pos)))
            {
                _deeperAsked = DateTime.Now;
                RecordDeeperRequested?.Invoke();
                Status?.Invoke("Recording 2 levels deeper from now on: the calls below come with the next calls of these functions.");
                InvalidateMeasure();
                InvalidateVisual();
                e.Handled = true;
                return;
            }
            // "⇄ 3" at a folded row: the rows with those links opened.
            var linksIn = _linksInChips.FirstOrDefault(c => c.Area.Contains(pos));
            if (linksIn.Box != null)
            {
                OpenLinksIn(linksIn.Box);
                e.Handled = true;
                return;
            }
            // A link to another thread (→ it signals, ← it was woken by): that thread's box, at the call.
            var link = _linkChips.FirstOrDefault(c => c.Area.Contains(pos));
            if (link.Thread != null)
            {
                _jumped = true;
                JumpToCall(link.Thread, link.Node);
                e.Handled = true;
                return;
            }
            // A row (its name too): selected; Enter or F12 opens its source, a double-click its own box
            // (a click on the name opened Visual Studio at once).
            if (RowAt(pos) is (Box selBox, int selRow) && !_toggles.Any(t => t.Area.Contains(pos)))
            {
                Select(selBox, selRow, history: true);
                e.Handled = true;
                return;
            }
            // A module's calls before and after main: pressed here, their window opens on the release over it.
            var init = _initButtons.FirstOrDefault(t => t.Area.Contains(pos));
            if (init.Module != null)
            {
                InitExitRequested?.Invoke(init.Module);
                e.Handled = true;
                return;
            }
            var expandAll = _boxExpandAll.FirstOrDefault(t => t.Area.Contains(pos));
            if (expandAll.Box != null)
            {
                if (expandAll.Open)
                    ExpandAllIn(expandAll.Box);
                else
                    CollapseAllIn(expandAll.Box);
                e.Handled = true;
                return;
            }
            // + / − in a box's header: one level of its calls opened or folded.
            var button = _boxButtons.FirstOrDefault(t => t.Area.Contains(pos));
            if (button.Box != null)
            {
                if (button.Open)
                    ExpandLevel(button.Box);
                else
                    CollapseLevel(button.Box);
                e.Handled = true;
                return;
            }
            // ▸ / ▾: a call's calls shown or hidden; the page laid out again.
            var toggle = _toggles.FirstOrDefault(t => t.Area.Contains(pos));
            if (toggle.Key != null)
            {
                bool wasOpen = IsOpen(toggle.Key);
                SetOpen(toggle.Key, !wasOpen);
                // Folded: what is below it too, so opened again it shows one level (it showed the rows below as they were).
                if (wasOpen)
                    foreach (var key in KeysBelow(toggle.Key))
                        SetOpen(key, false);
                ExpandedChanged?.Invoke(this, EventArgs.Empty);
                using (Perf.Time("click: Layout()"))
                    Layout();
                InvalidateMeasure();
                InvalidateVisual();
                Replay();
                e.Handled = true;
                return;
            }
            var p = pos;
            if (GroupAt(p) is Group group)
            {
                // Open or close the group; the page is laid out again.
                if (!_collapsed.Remove(group.Key))
                    _collapsed.Add(group.Key);
                Layout();
                InvalidateMeasure();
                InvalidateVisual();
                Replay();
                e.Handled = true;
                return;
            }
            var menu = _menus.FirstOrDefault(m => m.Area.Contains(p));
            if (menu.Box != null)
            {
                SelectBox(menu.Box);
                OpenPick(menu.Box, menu.Area);
                e.Handled = true;
                return;
            }
            // Header clicks select just the box. Thread picking stays on the labels below.
            if (BoxAt(p) is Box b && (p.Y < b.Area.Top + HeaderHeight || SelectedBoxKey != b.Key))
            {
                _toolTip.IsOpen = false;
                SelectBox(b);
                e.Handled = true;
            }
        }

        // A box's threads, a line each: "Only" (its own calls on the rows, the boxes of its tree it was not in grey; again: all
        // threads) and "Own box" (it to a box of its own; per thread, for kinds of many threads). In a
        // thread's own box: back to its kind's box (as its ×).
        void OpenPick(Box b, Rect at)
        {
            var list = new StackPanel();
            // A framed text button; its Tag (the thread's label > its text) lets the tests find it.
            FrameworkElement Button(string text, string tag, bool on, Action act)
            {
                var label = new TextBlock
                {
                    Text = text, Tag = tag, FontFamily = new FontFamily("Segoe UI"), FontSize = 11, Foreground = on ? TextBrush : Theme.Brush("Accent"),
                    FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal, Cursor = Cursors.Hand,
                };
                var frame = new Border
                {
                    Child = label, Padding = new Thickness(6, 0, 6, 1), Margin = new Thickness(6, 0, 0, 0), CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(1), BorderBrush = on ? ChipSelectedPen.Brush : ChipPen.Brush,
                    Background = on ? ChipSelectedFill : ChipFill, Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center,
                };
                frame.MouseEnter += (s, e) => label.TextDecorations = TextDecorations.Underline;
                frame.MouseLeave += (s, e) => label.TextDecorations = null;
                frame.MouseLeftButtonUp += (s, e) =>
                {
                    _pick.IsOpen = false;
                    act();
                    InvalidateVisual();
                };
                return frame;
            }
            void Line(string text, Brush brush, params FrameworkElement[] buttons)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 2, 8, 2) };
                var label = new TextBlock
                {
                    Text = text, FontFamily = new FontFamily("Segoe UI"), FontSize = 11.5, Foreground = brush, MinWidth = 150,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
                };
                line.Children.Add(label);
                foreach (var button in buttons)
                    line.Children.Add(button);
                list.Children.Add(line);
            }
            if (ThreadCallTree.IsSplitName(b.Kind, out _, out uint own))
            {
                foreach (var (id, here) in b.Ids)
                    Line(LabelText(id) + (here ? "   here now" : ""), here ? HereBrush : TextBrush,
                        Button("Back to the shared box", LabelText(id) + ">Back", false, () => RequestSplit(own, false)));
            }
            else
            {
                bool can = CanSplit(b), several = b.Ids.Count > 1;
                foreach (var (id, here) in b.Ids.OrderByDescending(x => x.Here).ThenBy(x => x.Id))
                {
                    string name = LabelText(id);
                    var buttons = new List<FrameworkElement>();
                    if (several)
                        buttons.Add(Button("Only", name + ">Only", id == _only, () => Only = id != _only ? id : 0));
                    if (can)
                        buttons.Add(Button("Own box", name + ">Own box", false, () =>
                        {
                            if (_only == id)
                                Only = 0; // its own box shows its own calls
                            if (b.OwnFrom != null)
                                RequestCallBox(b, id);
                            else
                                RequestSplit(id, true);
                        }));
                    Line(name + (here ? "   here now" : ""), here ? HereBrush : TextBrush, buttons.ToArray());
                }
            }
            _pick.Child = new Border
            {
                Background = Theme.White, BorderBrush = BoxPen.Brush, BorderThickness = new Thickness(1), Padding = new Thickness(0, 3, 0, 3),
                Child = new ScrollViewer { Content = list, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            };
            _pick.PlacementTarget = this;
            _pick.HorizontalOffset = at.Left;
            _pick.VerticalOffset = at.Bottom + 1;
            _toolTip.IsOpen = false;
            _pick.IsOpen = true;
        }

        double Dpi()
        {
            try
            {
                return VisualTreeHelper.GetDpi(this).PixelsPerDip;
            }
            catch (InvalidOperationException)
            {
                return 1;
            }
        }

        static void Trim(FormattedText text, double width)
        {
            text.MaxTextWidth = Math.Max(1, width);
            text.MaxLineCount = 1;
            text.Trimming = TextTrimming.CharacterEllipsis;
        }

        static FormattedText Text(string s, Typeface face, double size, Brush brush, double dpi) =>
            new FormattedText(s, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, brush, dpi);

        // A text's width, kept: the layout measures every row's name for its box's width at every page, also the rows far
        // from the window (all of Godot's main box opened: 100,000 names measured every 10 s, seconds each time; the names
        // repeat from page to page). Emptied when it gets large.
        static readonly Dictionary<(string Text, Typeface Face, double Size, double Dpi), double> s_widths =
            new Dictionary<(string, Typeface, double, double), double>();

        static double TextWidth(string s, Typeface face, double size, double dpi)
        {
            var key = (s, face, size, dpi);
            if (s_widths.TryGetValue(key, out double width))
                return width;
            if (s_widths.Count > 500_000)
                s_widths.Clear();
            return s_widths[key] = Text(s, face, size, TextBrush, dpi).Width;
        }

        // The rows' texts as finished drawings, kept between drawings of the page: most are the same
        // every time (names, counts of calls not made meanwhile). WPF lays a text out again each time
        // it is drawn; that was most of the page's drawing time (opened: 50 ms on every update).
        readonly Dictionary<(string, Typeface, double, Brush, int), (Drawing Drawing, double Width)> _rowTexts =
            new Dictionary<(string, Typeface, double, Brush, int), (Drawing, double)>();
        // The numbers apart: a count that goes up is a new text at every update, and the names went with them when there were
        // too many.
        readonly Dictionary<(string, Typeface, double, Brush, int), (Drawing Drawing, double Width)> _numberTexts =
            new Dictionary<(string, Typeface, double, Brush, int), (Drawing, double)>();
        double _rowTextsDpi;
        (Drawing Drawing, double Width) RowText(string s, Typeface face, double size, Brush brush, double dpi, double maxWidth = 0, int quiet = 0, bool number = false)
        {
            if (dpi != _rowTextsDpi)
            {
                _rowTexts.Clear();
                _numberTexts.Clear();
                _rowTextsDpi = dpi;
            }
            var texts = number ? _numberTexts : _rowTexts;
            if (texts.Count > 20000)
                texts.Clear();
            var key = (s, face, size, brush, (int)Math.Round(maxWidth) * 1000 + Math.Min(quiet, 999));
            if (texts.TryGetValue(key, out var kept))
                return kept;
            var text = Text(s, face, size, brush, dpi);
            if (quiet > 0 && quiet <= s.Length) // the first characters grey and not bold (a row's "F4: ")
            {
                text.SetForegroundBrush(DimTextBrush, 0, quiet);
                text.SetFontWeight(FontWeights.Normal, 0, quiet);
                text.SetFontSize(11, 0, quiet); // the IDs a size smaller
            }
            if (maxWidth > 0 && text.WidthIncludingTrailingWhitespace > maxWidth)
                Trim(text, maxWidth);
            var drawing = new DrawingGroup();
            using (var c = drawing.Open())
                c.DrawText(text, new Point(0, 0));
            drawing.Freeze();
            return texts[key] = (drawing, maxWidth > 0 ? Math.Min(text.WidthIncludingTrailingWhitespace, maxWidth) : text.WidthIncludingTrailingWhitespace);
        }

        // The counts drawn are those of an update kept for CountsMs: with every update (six a second) their digits ran too fast
        // to be read. All rows' of the same one, also of a row that comes into view meanwhile (opened, scrolled to), so a row's
        // sum fits its calls'; the colours, waits and times go with every update. The calls per second in the thread list are of
        // that update too: both change at the same moment.
        const double CountsMs = 250;
        IReadOnlyDictionary<string, double>? _countsRates;

        /// <summary>The kinds' calls per second changed (KindInfo.CallRate), with the counts in the boxes.</summary>
        public event Action? RatesChanged;

        double RateOf(string kind, StoryView? story) => _countsRates != null && _countsRates.TryGetValue(kind, out double rate) ? rate
            : story != null && story.CallRates.TryGetValue(kind, out rate) ? rate : 0;
        Dictionary<(string Kind, string Key), CallTreeNode> _countsNodes = new Dictionary<(string, string), CallTreeNode>();
        Dictionary<string, Dictionary<int, CallTreeNode>> _countsOwn = new Dictionary<string, Dictionary<int, CallTreeNode>>(StringComparer.Ordinal);
        Dictionary<string, Dictionary<int, CallTreeNode>> _countsPicked = new Dictionary<string, Dictionary<int, CallTreeNode>>(StringComparer.Ordinal);
        DateTime _countsAt;
        uint _countsOnly;
        System.Windows.Threading.DispatcherTimer? _countsTimer;

        void NewCounts()
        {
            if (ReferenceEquals(_countsNodes, _current) && _countsOnly == _only)
                return;
            double left = CountsMs - (DateTime.UtcNow - _countsAt).TotalMilliseconds;
            if (_countsOnly == _only && left > 0 && left <= CountsMs)
            {
                // Drawn when it is time, also when no update comes any more (frozen, the program ended).
                if (_countsTimer == null)
                {
                    _countsTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(left) };
                    _countsTimer.Tick += (s, e) =>
                    {
                        _countsTimer?.Stop();
                        _countsTimer = null;
                        NewCounts();
                        InvalidateVisual();
                    };
                    _countsTimer.Start();
                }
                return;
            }
            _countsNodes = _current;
            _countsOwn = new Dictionary<string, Dictionary<int, CallTreeNode>>(_ownNodes, StringComparer.Ordinal);
            _countsPicked = _pickedNodes;
            _countsOnly = _only; // a thread picked: its counts at once
            _countsAt = DateTime.UtcNow;
            if (_lastStory == null)
                return;
            _countsRates = _lastStory.CallRates;
            foreach (var kind in Kinds)
                kind.CallRate = RateOf(kind.Kind, null);
            RatesChanged?.Invoke();
        }

        // As Counted, of the update kept (a call or box that is new since: of the present one).
        CallTreeNode? CountsOf(Box b, CallTreeNode n)
        {
            CallTreeNode? kept = null;
            if (_only != 0 && _pickedNodes.ContainsKey(b.Kind))
            {
                if (_countsPicked.TryGetValue(b.Kind, out var byId))
                    byId.TryGetValue(n.Id, out kept);
            }
            else if (b.OwnFrom != null && _ownNodes.ContainsKey(b.Key))
            {
                if (_countsOwn.TryGetValue(b.Key, out var own))
                    own.TryGetValue(n.Id, out kept);
            }
            else
                _countsNodes.TryGetValue((b.Kind, n.Key), out kept);
            return kept ?? Counted(b, n);
        }

        // A number of calls: every one of them up to ten million (seen going up), then shorter: the columns have one width (the
        // exact number: the row's tooltip).
        internal static string CountText(long calls) => calls < 10_000_000 ? calls.ToString("N0", CultureInfo.CurrentCulture)
            : calls < 10_000_000_000 ? (Math.Floor(calls / 1e4) / 100).ToString("N2", CultureInfo.CurrentCulture) + "M"
            : (Math.Floor(calls / 1e7) / 100).ToString("N2", CultureInfo.CurrentCulture) + "B";

        // The Greek capital letter (U+03A3), not the sum sign (U+2211): that one is higher than the letters and goes below their line.
        const string SumCaption = "Σ children calls";

        // "Σ children calls  self calls  self last call" over the rows' numbers, in the line of the box's threads, where there is room for them.
        void DrawColumnNames(DrawingContext dc, Box b, double from, double y, double dpi)
        {
            double right = RowsRight(b) - TextPad;
            var names = new[] { ("self last call", right), ("self calls", right - _rightRoom - WaitGap), (SumCaption, right - _rightRoom - WaitGap - _countRoom - WaitGap) };
            foreach (var (name, end) in names)
            {
                var text = RowText(name, Font, 10.5, DimTextBrush, dpi);
                if (end - text.Width < from + WaitGap)
                    return;
                DrawRowText(dc, text.Drawing, end - text.Width, y);
            }
        }

        // A row's tooltip: the calls below it.
        static string BelowTip(CallTreeNode n) => n.CallsBelow == 0 ? "" : $"\nchildren calls: {n.CallsBelow:N0}" +
            (n.BelowPerSecond >= 0.05 ? $" (now {n.BelowPerSecond.ToString(n.BelowPerSecond < 10 ? "0.#" : "N0", CultureInfo.CurrentCulture)} a second)" : "");

        static void DrawRowText(DrawingContext dc, Drawing text, double x, double y)
        {
            dc.PushTransform(new TranslateTransform(x, y));
            dc.DrawDrawing(text);
            dc.Pop();
        }

        static T Freeze<T>(T f) where T : Freezable
        {
            f.Freeze();
            return f;
        }
    }
}
