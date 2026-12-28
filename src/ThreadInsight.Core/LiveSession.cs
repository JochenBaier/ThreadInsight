// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace ThreadInsight.Core
{
    /// <summary>
    /// Polls a process's block on a background thread and publishes a ModelSnapshot after each
    /// poll. All DbgHelp work happens on that thread.
    /// </summary>
    public sealed class LiveSession : IDisposable
    {
        readonly SharedBlock _block;
        readonly Thread _thread;
        readonly Thread _drainer;
        volatile bool _stop;
        volatile bool _recordEvents = true;
        // The events read from the rings and not taken by an update yet, read by read, oldest first (Keep, TakeEvents).
        readonly object _eventsLock = new object();
        readonly Queue<ReadBatch> _queue = new Queue<ReadBatch>();
        ReadBatch? _lastQueued;
        ulong _completeTo = 1, _allReadTo = 1; // of the events taken (TakeEvents)
        long _queued; // events in it
        volatile bool _recording;
        // Until the first analysis mutes the hot functions (it needs the symbols: seconds in a large
        // program), the drainer mutes what is called very often, from the call counts alone.
        OsBlock? _os;
        volatile bool _analysed;
        readonly object _muteLock = new object();
        readonly CallRates _rates = new CallRates();
        readonly HashSet<ulong> _callsOs = new HashSet<ulong>(); // functions seen to make OS calls, also by threads that ended
        RawEdge[]? _drainTable;
        int _drains;
        // A burst after the start (a thread started later, with start-up code of its own: 12 million
        // events in a second, a ring holds 65,536): a ring overflowed. The drainer looks every 10 ms
        // and mutes early again until this time (the analysis of an update mutes the hot functions
        // too, but only every few hundred ms: in a real program one thread lost 541,453 events of its start,
        // lateburst 6.8 of its 12 million).
        DateTime _burstUntil;
        volatile bool _closing; // the OS block is closed: the drainer no longer mutes
        // Read events wait until an update takes them; none is dropped (before, the events beyond about a
        // second's work were dropped: 78 % with 8 MariaDB clients, the threads' stacks broken). At most MaxQueuedEvents
        // wait (32 bytes each: 1 GB); then the rings are not read until there is room again: what the program writes
        // meanwhile is lost in its rings (counted there), not read and thrown away.
        static readonly long MaxQueuedEvents =
            long.TryParse(Environment.GetEnvironmentVariable("THREADINSIGHT_QUEUE_EVENTS"), out long most) && most > 0 ? most : 32_000_000;
        // A read takes no more than the queue's room, and no more than ReadChunk at a time: a read is taken by an update
        // whole (one read of all rings went past the limit and made one long update).
        const long ReadChunk = 1 << 20;
        long ReadBudget() => Math.Max(0, Math.Min(ReadChunk, MaxQueuedEvents - _queued));
        // An update takes the oldest reads, about TakeSeconds of event work (as measured), at least MinTake; the rest
        // waits for the next update, which comes at once (an update with all of them took 20 s and more, and more came
        // meanwhile). Until measured (the first update loads the symbols), up to StartTake: the program's start. Behind,
        // BehindTakeSeconds: an update's own work (the page's trees, the passes over all pairs: about 0.45 s with 8 MariaDB
        // clients) is then paid for more events; with 0.5 s an update took 216,000 events on average, and the page fell
        // 22 s behind. 2.5 s: a page about every 3 s while behind, 84 % of the time for the events (1.5 s: 77 %). As event
        // passes between the page builds would give, without their context from an older update.
        const long MinTake = 200_000, StartTake = 8_000_000;
        const double TakeSeconds = 0.5, BehindTakeSeconds = 2.5;
        double _eventsPerSecond; // the story's speed (0: not measured yet)
        bool _wasBehind;         // events still waited after the last take
        volatile bool _programEnded; // the program exited: what the rings have now is all there will be
        // Behind, at least BehindOverhead times as much event work as the update's own work took the last time (its trees and
        // passes over all pairs grow with the program: MariaDB with 50 clients, 2.2 s an update for 2 s of events, and the
        // viewer took 330,000 of 670,000 events a second). At most MaxBehindTakeSeconds: the page comes that often.
        const double BehindOverhead = 3, MaxBehindTakeSeconds = 8;
        double _lastOverheadSeconds; // the last update's own work (without its events)
        double _analysedPerSecond;   // events an update takes per second of its whole work (the overload notice), smoothed
        long MaxTake => TestTake > 0 ? TestTake
            : _eventsPerSecond > 0 ? Math.Max(MinTake, (long)(_eventsPerSecond * (_wasBehind ? BehindTakeTime : TakeSeconds))) : StartTake;
        double BehindTakeTime => Math.Min(MaxBehindTakeSeconds, Math.Max(BehindTakeSeconds, BehindOverhead * _lastOverheadSeconds));
        // For tests (THREADINSIGHT_TAKE_EVENTS): every update takes about this many events (a slow viewer: the events in
        // many small parts, the page behind).
        static readonly long TestTake = long.TryParse(Environment.GetEnvironmentVariable("THREADINSIGHT_TAKE_EVENTS"), out long take) && take > 0 ? take : 0;

        // One read of the rings: its events (per slot) and when they were read.
        sealed class ReadBatch
        {
            public ReadBatch(List<SlotEvents> slots, long count, ulong completeTo, ulong allReadTo)
            {
                CompleteTo = completeTo;
                AllReadTo = allReadTo;
                Slots = slots;
                Count = count;
                ReadAt = DateTime.UtcNow.ToFileTimeUtc();
                ReadTsc = Tsc.Now ?? 0;
                QueuedAt = Stopwatch.GetTimestamp();
            }
            public readonly List<SlotEvents> Slots;
            public ulong CompleteTo;       // SharedBlock.CompleteTo after it
            public ulong AllReadTo;        // ... and AllReadTo
            public readonly long Count;
            public readonly long ReadAt;   // FILETIME, UTC
            public readonly ulong ReadTsc; // 0: not known
            public readonly long QueuedAt; // Stopwatch
        }
        // At a program's start its threads wait for the drainer when their ring is full (a start burst:
        // spdlog's main wrote 125,000 events in 12 ms, a ring holds 65,536), until the first analysis
        // mutes the hot functions (the second update), and for this many events at most: all of them go
        // through the first updates (an endless burst would make them take seconds). Eigen's Debug start
        // needs 1.3-1.5 M with the early muting (1 M ended the hold in 0.2 s, 0.6-0.8 M were lost).
        const long StartHoldEvents = 3_000_000;
        OsBlock? _holdOs;
        /// <summary>Experiment (--lossless): the start hold is kept until the first analysis, and the rings are read more
        /// often. Not a guarantee: the runtime's hold still ends when the reader does not keep up (100 ms per event), the
        /// program never hangs on the viewer; what is lost is counted (README: Known limits, Event loss). The queue drops
        /// nothing in any case. Static: set before the session starts.</summary>
        public static bool Lossless { get; set; }
        /// <summary>Experiment (--no-mute): the viewer mutes no function.</summary>
        public static bool NoMute { get; set; }
        OsBlock? _names; // its naming log, read by the drainer too
        OsBlock? _published; // where the read positions go (PublishRead; under _eventsLock)
        // The OS block for muting in a burst after the first analysis, also when attached (_os is only for a program
        // recorded from its start: its quick muting until the first analysis). Under _muteLock when cleared.
        volatile OsBlock? _burstOs;
        bool _pressure;      // a read since the drainer last looked lost events or brought a quarter of a ring (under _eventsLock)
        long _held;
        // Where events went (for tests and the drain text): read from the rings, lost in the rings (overflowed before
        // they were read), taken by the updates; the most waiting at once, how long the oldest taken one waited, how often
        // the rings were not read for a full queue, and how far behind the last page was.
        long _statRead, _statRingLost, _statTaken, _statTakes, _peakQueued, _notReadFull, _drainLate100, _lockWait100;
        double _lastFullAt = double.NegativeInfinity; // when the queue was last full (_statClock seconds)
        double _drainLateMaxMs, _lockWaitMaxMs;
        double _oldestAgeMs, _oldestAgeMaxMs, _behindMs, _behindMaxMs;
        readonly Stopwatch _statClock = Stopwatch.StartNew();
        readonly int[] _gcAtStart = { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };

        /// <summary>The drain's counts so far: read, lost in the rings, taken by the updates, waiting.</summary>
        public string DrainStats
        {
            get
            {
                double s = Math.Max(0.001, _statClock.Elapsed.TotalSeconds);
                long queued;
                lock (_eventsLock)
                    queued = _queued;
                return $"in {s:0} s: read {_statRead:N0} ({_statRead / s:N0}/s), lost in the rings {_statRingLost:N0} ({_statRingLost / s:N0}/s), " +
                    $"taken by the updates {_statTaken:N0} ({_statTaken / s:N0}/s) in {_statTakes:N0} updates; waiting now {queued:N0}, " +
                    $"at most {_peakQueued:N0} ({_peakQueued * 32 / 1e6:N0} MB, room for {MaxQueuedEvents:N0}); rings not read for a full queue: {_notReadFull:N0} times" +
                    Environment.NewLine +
                    $"the drainer woke late: at most {_drainLateMaxMs:N0} ms, {_drainLate100:N0} times more than 100 ms; " +
                    $"it waited for the queue's lock: at most {_lockWaitMaxMs:N0} ms, {_lockWait100:N0} times more than 100 ms" +
                    Environment.NewLine +
                    $"the oldest taken event waited (read to taken): last {_oldestAgeMs:N0} ms, at most {_oldestAgeMaxMs:N0} ms; " +
                    $"the page behind the program: last {_behindMs:N0} ms, at most {_behindMaxMs:N0} ms; events per second of event work {_eventsPerSecond:N0}" +
                    Environment.NewLine +
                    $"garbage collections: gen0 {GC.CollectionCount(0) - _gcAtStart[0]:N0}, gen1 {GC.CollectionCount(1) - _gcAtStart[1]:N0}, gen2 {GC.CollectionCount(2) - _gcAtStart[2]:N0}; " +
                    $"managed heap {GC.GetTotalMemory(false) / 1e6:N0} MB; viewer peak working set {PeakWorkingSetMb():N0} MB" +
                    (AppDomain.MonitoringIsEnabled ? $"; allocated in all {AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize / 1e9:N1} GB" : "") +
                    (Perf.On ? Environment.NewLine + Perf.Report() : "");
            }
        }

        /// <summary>The drain's numbers (the status bar's tooltip): since the start, and per second over the last 10 s.</summary>
        public sealed class DrainNumbers
        {
            public double Seconds;
            public long Read, RingLost, Taken, Takes, Waiting, MostWaiting, Room, NotReadFull;
            public double ReadPerSecond, RingLostPerSecond, TakenPerSecond; // the last 10 s (since the start, before 10 s)
            public double BehindMs, MostBehindMs, OldestWaitMs, MostOldestWaitMs, EventsPerSecondOfWork;
            public double SecondsSinceFull = double.PositiveInfinity; // since the queue was last full (infinite: never)
            public double AnalysedPerSecond; // events per second of the updates' whole work, measured while behind (0: not yet)
            public double UpdateEveryMs;     // the time between two updates while the program works (0: quiet, or not known yet; UpdateEvery)
            public double CallsPerSecond;    // the page's (set by the window)

            // The viewer can't keep up with the program: its queue was full lately (the program's events lost in its rings), or the page
            // is far behind. Or nothing waits, but the updates come seldom: nearly all calls are only counted, and the analysis of
            // so many functions takes long (MariaDB with one client: 30 million calls a second, new numbers every 3 s, and no word
            // about it). Shown: until the page caught up again (hysteresis, not on and off with each page).
            public const double OverloadBehindMs = 10_000, CaughtUpMs = 2_000, FullRecentSeconds = 30, SlowUpdateMs = 2_000, FineUpdateMs = 1_500;
            public bool Overloaded(bool shown) =>
                SecondsSinceFull < FullRecentSeconds || BehindMs > OverloadBehindMs || (shown && BehindMs > CaughtUpMs) ||
                UpdateEveryMs > (shown ? FineUpdateMs : SlowUpdateMs);

            /// <summary>What the overload notice says (Overloaded): still more coming than it can analyse, or catching up.</summary>
            public string OverloadText()
            {
                string N(double x) => x.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
                bool full = SecondsSinceFull < FullRecentSeconds;
                // The updates come seldom. Also with some events waiting for one of them: said in turns, the text changed every few seconds.
                if (!full && (BehindMs <= CaughtUpMs || UpdateEveryMs > FineUpdateMs && BehindMs <= OverloadBehindMs))
                    return $"This program is too busy to watch it smoothly: about {N(CallsPerSecond)} calls a second, new numbers only every " +
                        $"{N(Math.Max(2, UpdateEveryMs / 1000))} s. To watch it live, reduce the program's load (fewer clients, threads or requests).";
                string behind = $"the page is {N(BehindMs / 1000)} s behind";
                if (!full && AnalysedPerSecond > 0 && ReadPerSecond < AnalysedPerSecond)
                    return $"Thread::Insight is catching up: {behind}, {N(Waiting)} events from a time of more load than it can analyse wait for it.";
                behind = "The" + behind.Substring(3);
                // Full now, or a while ago (not "is full" for 30 s after it drained); what the rings lost is counted.
                string queue = !full ? "." : SecondsSinceFull < 2
                    ? "; its queue is full: the program's rings are not read meanwhile, what overflows them is lost (counted)."
                    : $"; its queue was full {N(SecondsSinceFull)} s ago: what overflowed the program's rings then is lost (counted).";
                return "Thread::Insight cannot keep up with this program: " +
                    $"about {N(ReadPerSecond)} events a second come in" + (AnalysedPerSecond > 0 ? $", it analyses about {N(AnalysedPerSecond)} a second. " : ". ") +
                    behind + queue + " To watch it live, reduce the program's load (fewer clients, threads or requests).";
            }
            public int Gen0, Gen1, Gen2;
            public double HeapMb, PeakWorkingSetMb;
        }

        // The counts at each update for the last 10 s (the rates in DrainNumbers).
        readonly Queue<(double At, long Read, long Lost, long Taken)> _statSamples = new Queue<(double, long, long, long)>();

        public DrainNumbers Numbers()
        {
            var n = new DrainNumbers { Seconds = _statClock.Elapsed.TotalSeconds };
            lock (_eventsLock)
            {
                n.Read = _statRead;
                n.RingLost = _statRingLost;
                n.Taken = _statTaken;
                n.Takes = _statTakes;
                n.Waiting = _queued;
                n.MostWaiting = _peakQueued;
                n.NotReadFull = _notReadFull;
                n.SecondsSinceFull = n.Seconds - _lastFullAt;
                n.BehindMs = _behindMs;
                n.MostBehindMs = _behindMaxMs;
                n.OldestWaitMs = _oldestAgeMs;
                n.MostOldestWaitMs = _oldestAgeMaxMs;
                var (at, read, lost, taken) = _statSamples.Count > 0 ? _statSamples.Peek() : (0, 0, 0, 0);
                double s = Math.Max(0.001, n.Seconds - at);
                n.ReadPerSecond = (n.Read - read) / s;
                n.RingLostPerSecond = (n.RingLost - lost) / s;
                n.TakenPerSecond = (n.Taken - taken) / s;
            }
            n.Room = MaxQueuedEvents;
            n.EventsPerSecondOfWork = _eventsPerSecond;
            n.AnalysedPerSecond = _analysedPerSecond;
            n.UpdateEveryMs = Volatile.Read(ref _updateEveryMs);
            n.Gen0 = GC.CollectionCount(0) - _gcAtStart[0];
            n.Gen1 = GC.CollectionCount(1) - _gcAtStart[1];
            n.Gen2 = GC.CollectionCount(2) - _gcAtStart[2];
            n.HeapMb = GC.GetTotalMemory(false) / 1e6;
            n.PeakWorkingSetMb = PeakWorkingSetMb();
            return n;
        }

        static double PeakWorkingSetMb()
        {
            using var me = Process.GetCurrentProcess();
            return me.PeakWorkingSet64 / 1e6;
        }

        const uint InitialRecordDepth = 16; // until the first wait call is seen, if the call graph has no estimate

        readonly ProcessWatch? _watch; // null: no access to the process (its end is still noticed, without exit code)

        // Held until the session's last write into the program's memory (CloseBlock): the program is this viewer's, and its
        // hooks are awake.
        readonly ProgramClaim _claim;

        LiveSession(SharedBlock block, ProgramClaim claim)
        {
            if (Perf.On)
            {
                AppDomain.MonitoringIsEnabled = true; // the bytes allocated, for the drain text
                _ = AllocationSampler.Instance; // THREADINSIGHT_ALLOC: listening from now on
            }
            _block = block;
            _claim = claim;
            // Above the program's and the other programs' threads: a build or a big program starting must not
            // delay the drain (a ring of 65,536 events overflows in tens of milliseconds at a high call rate).
            // Not TimeCritical: the drain needs milliseconds a second, and that level can starve the
            // mouse and the program being watched.
            _thread = new Thread(Run) { IsBackground = true, Name = "Thread::Insight poll", Priority = ThreadPriority.AboveNormal };
            _drainer = new Thread(Drain) { IsBackground = true, Name = "Thread::Insight drain", Priority = ThreadPriority.Highest };
            AtConstruction?.Invoke();
            _watch = ProcessWatch.Open(block.Pid); // last: what fails here leaves nothing open that TryStart does not know
        }
        /// <summary>For the start checks: a constructor that fails.</summary>
        internal static Action? AtConstruction;

        public int Pid => _block.Pid;
        bool _reset; // started over in a program already watched (TryStart)
        bool _again; // this viewer has had the program before: its hooks may not have slept since
        public int IntervalMs { get; set; } = 100;
        // Between two updates (not behind), at least PaceFactor times as long as the last one took: an update's work grows with
        // the program (its trees, the passes over all pairs), and a big program that is idle kept the viewer busy all the time
        // (MariaDB after a load: 114 % of a core, an update about 1 s every 100 ms). At most a third of a core then.
        // With hardly any new events (an idle program: only the times on the page change), at most a ninth (MariaDB after a load:
        // 48 % of a core, an update and its garbage every 2 s); the pause ends when WakeEvents events wait.
        // By the shortest of the last UsualOf updates: one alone can be slow (the start's load the names of all functions, 1.3 s
        // on a slow PC: 10 s of pause after it, and the threads started meanwhile came that late). A new thread, or one whose
        // kind is not known yet, does not wait as in an idle program.
        const double PaceFactor = 2, IdlePaceFactor = 8;
        const int UsualOf = 3;
        const long WakeEvents = 10_000;

        // Fewer calls a second, and hardly an event: a quiet program, looked at less often. Not too seldom: a large one's update takes
        // long for its many functions, not for its calls (MariaDB: 0.7 s, its few queries were shown up to 6 s late).
        const double QuietCallsPerSecond = 100_000, MostIdlePauseMs = 3_000;

        // How far apart the updates are while the program works, by their usual work (DrainNumbers.UpdateEveryMs). 0: so few calls that
        // less load would hardly change it (MariaDB: every 2.4 s with 28,000 calls a second and with 113,000; every 3 s with 25 million,
        // every 5 s with 45 million).
        const double BusyCallsPerSecond = 10_000_000;
        internal static double UpdateEvery(double usualMs, bool behind, double callsPerSecond) =>
            callsPerSecond < BusyCallsPerSecond ? 0 : behind ? usualMs : usualMs * (1 + PaceFactor);
        internal static double Pause(double usualMs, bool idle) =>
            Math.Min(10_000, idle ? Math.Max(PaceFactor * usualMs, Math.Min(MostIdlePauseMs, IdlePaceFactor * usualMs)) : PaceFactor * usualMs);
        double _updateEveryMs;

        /// <summary>
        /// The analysis waits until then (UTC ticks; the window is being scrolled), at most MaxHoldMs at a time; the
        /// events are read on meanwhile. After a long load an analysis made so much garbage that .NET collected every
        /// 28 ms and each collection stopped the window: scrolling ran at 13 frames a second.
        /// </summary>
        public long HoldUntilTicks;
        const int MaxHoldMs = 3000;

        /// <summary>Let the program record call events (for the call trees, the waits and the wakes). Costs
        /// a few ns per call in the program.</summary>
        public bool RecordEvents { get => _recordEvents; set => _recordEvents = value; }

        /// <summary>Threads (ids) whose own call tree the snapshots include (the call tree shows one thread).</summary>
        public IReadOnlyCollection<uint> DetailThreads { get => Volatile.Read(ref _detailThreads); set => Volatile.Write(ref _detailThreads, value); }

        /// <summary>The thread kinds whose call trees the view shows (null: all); the others come without their tree.</summary>
        public IReadOnlyCollection<string>? ShownKinds { get => Volatile.Read(ref _shownKinds); set => Volatile.Write(ref _shownKinds, value); }
        IReadOnlyCollection<string>? _shownKinds;

        /// <summary>Threads shown in a box of their own (each its own tree, StoryBuilder.SplitThreads).</summary>
        public IReadOnlyCollection<uint> SplitThreads { get => Volatile.Read(ref _splitThreads); set => Volatile.Write(ref _splitThreads, value); }
        IReadOnlyCollection<uint> _splitThreads = Array.Empty<uint>();
        IReadOnlyCollection<uint> _detailThreads = Array.Empty<uint>();

        /// <summary>Levels recorded beyond the usual depth, for expanding calls further (0..8).</summary>
        public int ExtraRecordDepth { get => _extraDepth; set => _extraDepth = Math.Max(0, Math.Min(8, value)); }
        volatile int _extraDepth;

        /// <summary>How the process ended (null while it runs). Set before the snapshot that says it exited.</summary>
        public ProcessExit? Exit { get; private set; }

        /// <summary>How the recording began (from the program's start or at an attach), for the page text.</summary>
        public string? StartNote { get; private set; }

        /// <summary>False when the program could not be switched to recording.</summary>
        public bool RecordingAvailable { get; private set; } = true;

        /// <summary>Records from the next update on into this file (a .lvrec: see RecordingWriter); null: stops.</summary>
        public void Record(string? path)
        {
            lock (_recordLock)
            {
                _recordTo = path;
                _recordChange = true;
            }
        }
        readonly object _recordLock = new object();
        string? _recordTo;
        bool _recordChange;
        RecordingWriter? _writer;

        /// <summary>The recording being made (null: none): its file, updates and events so far.</summary>
        public (string Path, long Updates, long Events, long Bytes)? Recording
        {
            get
            {
                var w = _writer;
                return w == null ? null : (w.Path, w.Updates, w.Events, w.Bytes);
            }
        }

        /// <summary>The program's name (for a recording).</summary>
        public string ProcessName { get; private set; } = "process";

        // On the poll thread, at an update's start: a recording begun or ended as asked.
        void ApplyRecord(RecordTap tap, LiveModel model)
        {
            string? to;
            lock (_recordLock)
            {
                if (!_recordChange)
                    return;
                _recordChange = false;
                to = _recordTo;
            }
            _writer?.Dispose();
            _writer = null;
            tap.Recording = false;
            if (to == null)
                return;
            tap.Recording = true;
            _writer = new RecordingWriter(to, new RecordingHeader
            {
                TscPerSecond = _block.TscPerSecond, StartTsc = _block.StartTsc, StartFiletime = _block.StartFiletime, Pid = _block.Pid,
                ProcessName = ProcessName, StartNote = model.StartNote, MutedMax = tap.MutedMax, HasOs = tap.HasOs, RecordedAt = DateTime.Now,
            }, tap);
        }

        /// <summary>Raised on the polling thread.</summary>
        public event Action<ModelSnapshot>? SnapshotReady;
        public event Action<Exception>? Failed;

        /// <param name="recordTo">A recording from the first update on (set later with Record, its start is missing).</param>
        /// <summary>
        /// reset: start over in a program that has been watched for a while (or a stopped one: a breakpoint): its counts so
        /// far are the zero, its muted functions are unmuted, and its threads announce the frames they are in again.
        /// </summary>
        /// <param name="problem">Why null is returned ("process 12 ...").</param>
        /// <param name="claim">The program's claim (ProgramWait.Look): the session's from now on, but for a null returned.
        /// Null: attached to by hand.</param>
        public static LiveSession? TryStart(int pid, out string? problem, string? recordTo = null, bool reset = false, ProgramClaim? claim = null)
        {
            if (claim != null && claim.Pid != pid)
                throw new ArgumentException($"The claim of process {claim.Pid}, not of {pid}.", nameof(claim));
            problem = null;
            var block = SharedBlock.TryOpen(pid);
            if (block == null)
            {
                problem = SharedBlock.Problem(pid) ?? (SharedBlock.Is32Bit(pid) ? SharedBlock.Only64Bit : null) ?? "has no Thread::Insight block (is it built with Thread::Insight?)";
                return null;
            }
            // From here on until the thread runs: what fails closes all of it. (The claim was lost: the program stood until a
            // garbage collection, or for 30 s.)
            ProgramClaim? own = null;
            LiveSession? session = null;
            try
            {
                own = claim == null ? ProgramClaim.ByHand(pid, out problem)
                    : claim.HandOver() ?? throw new ArgumentException("The claim was given up or handed over before.", nameof(claim));
                if (own == null) // before anything is changed in the program
                {
                    block.Dispose();
                    return null;
                }
                if (reset)
                    block.CaptureBaseline();
                bool again;
                lock (s_hadBefore)
                    again = !s_hadBefore.Add(pid);
                session = new LiveSession(block, own) { _reset = reset, _again = reset || again };
                try
                {
                    using var process = Process.GetProcessById(pid);
                    session.ProcessName = process.ProcessName;
                }
                catch (Exception e) when (e is ArgumentException || e is InvalidOperationException)
                {
                    // ended already (InvalidOperationException: between the two lines)
                }
                if (recordTo != null)
                    session.Record(recordTo);
                session._thread.Start();
                return session;
            }
            catch
            {
                if (session != null)
                    session.CloseBlock();
                else
                    try
                    {
                        block.Dispose();
                    }
                    finally
                    {
                        own?.Dispose(); // in any case: the program waits for it
                    }
                throw;
            }
        }

        // Empties the rings every 50 ms while recording, so they do not overflow while an update runs
        // (the first one loads the symbols of every function: seconds in a large program, and a
        // program that records since its start fills its rings meanwhile: 500,000 events were lost
        // in a real program).
        void Drain()
        {
            try
            {
                DrainLoop();
            }
            catch (Exception e)
            {
                // Not on this thread: an exception here would end the viewer. The poll thread reads
                // the rings itself again (TakeEvents).
                _recording = false;
                if (!_stop)
                    Failed?.Invoke(e);
            }
            finally
            {
                // A close that could not wait for the drainer: done now, nothing reads the block any more.
                bool close;
                lock (_closeLock)
                {
                    _drainEnded = true;
                    close = _closeWhenDrainEnds;
                }
                if (close)
                    CloseBlock();
            }
        }

        long _endedLookedAt; // when the drainer last looked for ended threads (Stopwatch ticks)

        void DrainLoop()
        {
            while (!_stop && !_runEnded)
            {
                // Every 10 ms until the first analysis (it mutes the hot functions), then every 50 ms: a
                // thread's start-up code in a Debug build writes more than a ring holds (65,536 events)
                // in 50 ms (spdlog's main lost 59,000 of its start: its sinks, pool and threads).
                bool burst = DateTime.UtcNow < _burstUntil;
                int sleep = _analysed && !burst && !Lossless ? 50 : 10;
                long before = Stopwatch.GetTimestamp();
                Thread.Sleep(sleep);
                // How much longer than asked the drainer was away (the system, a garbage collection that stops all
                // threads): a ring holds 262,144 events, a quarter of a second of a thread writing a million a second.
                double late = (Stopwatch.GetTimestamp() - before) * 1e3 / Stopwatch.Frequency - sleep;
                _drainLateMaxMs = Math.Max(_drainLateMaxMs, late);
                if (late > 100)
                    _drainLate100++;
                // Ended threads' final pairs, before the runtime gives their slots to new threads (after 2 s): an update can
                // come later than that (behind under load, or paced while the program is quiet). About every 100 ms.
                if (Stopwatch.GetTimestamp() - _endedLookedAt > Stopwatch.Frequency / 10)
                {
                    _endedLookedAt = Stopwatch.GetTimestamp();
                    _block.CaptureEnded();
                }
                if (!_recording)
                    continue;
                bool overflowed;
                long asked = Stopwatch.GetTimestamp();
                lock (_eventsLock)
                {
                    double waited = (Stopwatch.GetTimestamp() - asked) * 1e3 / Stopwatch.Frequency;
                    _lockWaitMaxMs = Math.Max(_lockWaitMaxMs, waited);
                    if (waited > 100)
                        _lockWait100++;
                    if (!_recording || _stop)
                        continue;
                    _names?.ReadNameLog(); // a ring: read often (a server's connections churn)
                    if (_queued >= MaxQueuedEvents)
                    {
                        _notReadFull++; // what comes meanwhile is lost in the rings (counted there), not read and dropped
                        _lastFullAt = _statClock.Elapsed.TotalSeconds;
                        PublishRead(); // still reading: the runtime sees the rings fill and mutes more
                        continue;
                    }
                    Keep(_block.ReadEvents(ReadBudget()));
                    overflowed = _pressure;
                    _pressure = false;
                }
                // The first look right away (its baseline was taken while the program waited at its
                // start), then every 20 ms; outside the lock: the rings are emptied meanwhile.
                var early = _analysed ? _burstOs : _os;
                if (_analysed && !_closing && overflowed && early != null)
                {
                    _burstUntil = DateTime.UtcNow.AddSeconds(1);
                    if (!burst)
                    {
                        // The call counts now, to tell the rates from at the next look (10 ms): the
                        // last ones are from the program's start.
                        _rates.Restart();
                        MuteEarly(early);
                        _drains = 0;
                        continue;
                    }
                }
                if ((!_analysed || burst && !_closing) && early != null && _drains++ % 2 == 0)
                    MuteEarly(early);
            }
        }

        // Read events into the queue, as one read (under _eventsLock).
        void Keep(List<SlotEvents> read)
        {
            if (_holdOs != null)
            {
                _held += read.Sum(r => (long)r.Events.Length);
                if (!Lossless && (_analysed || _held > StartHoldEvents))
                    ReleaseHold();
            }
            PublishRead();
            // A ring overflowed, or one read brought a quarter of a ring (the next may overflow): the drainer mutes early
            // again (burst mode), before a loss (it waited for one: the 50 ms after it lost wideburst's late burst).
            uint quarter = _block.RingSize / 4;
            if (read.Any(r => r.Lost > 0 || quarter > 0 && r.Events.Length >= quarter))
                _pressure = true;
            long incoming = read.Sum(r => (long)r.Events.Length);
            _statRead += incoming;
            _statRingLost += read.Sum(r => (long)r.Lost);
            var slots = read.Where(r => r.Events.Length > 0 || r.Lost > 0).ToList();
            if (slots.Count == 0)
            {
                // Nothing new: what is waiting in the queue, or was taken last, is complete up to this read now.
                if (_queue.Count > 0)
                    (_lastQueued!.CompleteTo, _lastQueued.AllReadTo) = (_block.CompleteTo, _block.AllReadTo);
                else
                    (_completeTo, _allReadTo) = (_block.CompleteTo, _block.AllReadTo);
                return;
            }
            _queue.Enqueue(_lastQueued = new ReadBatch(slots, incoming, _block.CompleteTo, _block.AllReadTo));
            _queued += incoming;
            _peakQueued = Math.Max(_peakQueued, _queued);
        }

        // How far each ring is read, then that the reader is reading (under _eventsLock): the runtime's hold at the start
        // waits for these positions, and its muting looks at them all the time (lv_runtime.cpp, kPressureMuteCalls).
        void PublishRead()
        {
            if (_published == null)
                return;
            foreach (var kv in _block.EventsRead)
                _published.SetRead(kv.Key, kv.Value);
            _published.SetReaderTick();
        }

        // The positions are not to be trusted (under _eventsLock).
        void Unpublish()
        {
            try
            {
                _published?.SetReaderTick(false);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ObjectDisposedException)
            {
            }
        }

        // Under _eventsLock.
        void ReleaseHold()
        {
            _holdOs?.SetHold(false);
            _holdOs = null;
        }

        // The program has ended: the functions of the events not taken yet; null: some are still in the rings (asked under the
        // lock: during the drainer's read, or with a full queue, "nothing left" was not true, and the .pdb was closed early).
        HashSet<ulong>? WaitingFunctions()
        {
            var functions = new HashSet<ulong>();
            lock (_eventsLock)
            {
                if (_block.AnyUnread())
                    return null;
                foreach (var batch in _queue)
                    foreach (var slot in batch.Slots)
                        foreach (var e in slot.Events)
                            functions.Add(e.Function);
            }
            return functions;
        }

        // The oldest waiting reads, about MaxTake events (whole reads, at least one), after reading the rings once more;
        // when they were read (the page shows that moment), and whether reads are still waiting.
        // CompleteTo, AllReadTo: the events taken so far are all there are before this time (StoryBuilder.Process).
        (List<SlotEvents> Events, long ReadAt, ulong ReadTsc, bool Behind, ulong CompleteTo, ulong AllReadTo) TakeEvents()
        {
            lock (_eventsLock)
            {
                if (_queued < MaxQueuedEvents)
                {
                    // Ended, nothing read, yet events left in the rings: they can't be read (a slot its thread was taking
                    // when the program ended). Lost, not waited for forever, not left out silently.
                    Keep(_programEnded ? _block.ReadEventsAtEnd(ReadBudget()) : _block.ReadEvents(ReadBudget()));
                }
                else
                {
                    _notReadFull++;
                    _lastFullAt = _statClock.Elapsed.TotalSeconds;
                }
                var events = new List<SlotEvents>();
                long taken = 0, max = MaxTake;
                ReadBatch? first = null, last = null;
                while (_queue.Count > 0 && (taken == 0 || taken + _queue.Peek().Count <= max))
                {
                    last = _queue.Dequeue();
                    (_completeTo, _allReadTo) = (last.CompleteTo, last.AllReadTo);
                    first ??= last;
                    events.AddRange(last.Slots);
                    taken += last.Count;
                }
                _queued -= taken;
                _statTaken += taken;
                _statTakes++;
                double sampleAt = _statClock.Elapsed.TotalSeconds;
                _statSamples.Enqueue((sampleAt, _statRead, _statRingLost, _statTaken));
                while (_statSamples.Count > 1 && sampleAt - _statSamples.Peek().At > 10)
                    _statSamples.Dequeue();
                if (first != null)
                {
                    _oldestAgeMs = (Stopwatch.GetTimestamp() - first.QueuedAt) * 1e3 / Stopwatch.Frequency;
                    _oldestAgeMaxMs = Math.Max(_oldestAgeMaxMs, _oldestAgeMs);
                }
                // Also when the rings still have events the last read left (its budget): the queue alone said "all taken"
                // while they waited, and the session ended with them.
                bool behind = _wasBehind = _queue.Count > 0 || _block.LeftUnread;
                long nowAt = DateTime.UtcNow.ToFileTimeUtc();
                // All read events taken: the page is of now. Else of the last read taken (its later events wait).
                if (!behind || last == null)
                {
                    _behindMs = 0;
                    return _programEnded && !behind ? (events, nowAt, Tsc.Now ?? 0, false, ulong.MaxValue, ulong.MaxValue)
                        : (events, nowAt, Tsc.Now ?? 0, false, _completeTo, _allReadTo);
                }
                _behindMs = (nowAt - last.ReadAt) / 1e4;
                _behindMaxMs = Math.Max(_behindMaxMs, _behindMs);
                return (events, last.ReadAt, last.ReadTsc, true, _completeTo, _allReadTo);
            }
        }

        /// <summary>Events read and not taken by an update yet.</summary>
        public long EventsWaiting
        {
            get
            {
                lock (_eventsLock)
                    return _queued;
            }
        }

        // After an update: how fast the story takes events (its own time, without the passes over all pairs), for the next take.
        void Measured(long events, double storyMs)
        {
            if (events < 10_000 || storyMs <= 0)
                return; // too few to tell
            double perSecond = events / (storyMs / 1000);
            _eventsPerSecond = _eventsPerSecond <= 0 ? perSecond : _eventsPerSecond * 0.7 + perSecond * 0.3;
        }

        bool SetRecording(bool on, uint depth)
        {
            lock (_eventsLock)
            {
                // The reader's positions start anew in it (SharedBlock): the runtime must not take the old ones as
                // current meanwhile (skipped events taken for unread ones, new work muted). Not
                // trusted until the new ones are published, right after.
                Unpublish();
                bool done = _block.SetRecording(on, depth);
                _recording = on && done;
                if (_recording)
                    PublishRead();
                return done;
            }
        }

        // Every 20 ms until the first analysis (it mutes the hot functions, but needs the symbols:
        // seconds in a large program; meanwhile a thread started later, an asio io thread, filled its
        // ring): the functions called more than EarlyHotCallsPerSecond times a second since the last
        // look, from the call counts alone. Not OS calls, nor a function that makes OS calls itself (a
        // wait in a loop: its waits would lose their caller).
        void MuteEarly(OsBlock os)
        {
            if (NoMute)
                return;
            const double EarlyHotCallsPerSecond = 2000, EarlyMaxCallsPerSecond = 250_000; // calls: an enter and an exit event each
            os.ReadMuted();
            var snapshot = _block.Read(ref _drainTable);
            // After the counts: every OS function in them is in the list (a hooked one was published before its first call).
            os.ReadApis();
            var apis = os.Apis;
            foreach (var e in snapshot.Edges)
                if (apis.ContainsKey(e.Callee) && !(os.IsSignal(e.Callee) && os.IsMuted(e.Callee))) // (a muted signal: FlowAnalysis)
                    _callsOs.Add(e.Caller);
            var called = _rates.Look(snapshot, DateTime.UtcNow);
            if (called == null)
                return;
            var rates = called.Where(kv => !apis.ContainsKey(kv.Key) && !_callsOs.Contains(kv.Key))
                .Select(kv => (Function: kv.Key, Rate: kv.Value)).ToList();
            var hot = rates.Where(r => r.Rate > EarlyHotCallsPerSecond).Select(r => r.Function).ToList();
            // Also when the others together are more than the viewer reads (Eigen's Debug templates:
            // 1,500 functions under the threshold each, 4.5 million events a second, the start's hold
            // used up in 0.2 s): the most called of them, until the rest is under EarlyMaxCallsPerSecond.
            var taken = new HashSet<ulong>(hot);
            double rest = rates.Where(r => !taken.Contains(r.Function) && !os.IsMuted(r.Function)).Sum(r => r.Rate);
            foreach (var r in rates.Where(r => !taken.Contains(r.Function) && !os.IsMuted(r.Function)).OrderByDescending(r => r.Rate))
            {
                if (rest <= EarlyMaxCallsPerSecond)
                    break;
                hot.Add(r.Function);
                rest -= r.Rate;
            }
            if (hot.Count > 0)
                lock (_muteLock)
                    if (_os == os || _burstOs == os) // not after the session closed it
                        os.Mute(hot);
        }

        // After the program's end nothing new comes, but what is shown may change: a thread chosen in
        // a block needs its own tree, a kind chosen later its tree (the last update had all kinds,
        // the threads' own trees only of those chosen then). Each change: the trees again, from the
        // end state, without events.
        void ServeAfterEnd(LiveModel model, ISymbols symbols, BlockSnapshot snapshot, long readAt, IReadOnlyList<string> quiet)
        {
            var shown = model.ShownKinds;
            var details = model.DetailThreads;
            while (!_stop)
            {
                Thread.Sleep(IntervalMs);
                var nowShown = ShownKinds;
                var nowSplit = SplitThreads; // before the details: a call's own box sets those first, then a new list here
                var nowDetails = DetailThreads;
                bool more = nowShown != null && (shown == null ? false : !nowShown.All(shown.Contains)) || !nowDetails.All(details.Contains);
                bool split = !ReferenceEquals(nowSplit, model.SplitThreads);
                if (!more && !split)
                    continue;
                model.SplitThreads = nowSplit;
                model.ShownKinds = shown = nowShown == null || shown == null ? null : shown.Concat(nowShown).Distinct().ToList();
                model.DetailThreads = details = details.Concat(nowDetails).Distinct().ToList();
                var update = model.Update(snapshot, symbols, true, Array.Empty<SlotEvents>(), readAt, 0, ulong.MaxValue);
                update.QuietThreads = quiet;
                update.HandedAt = DateTime.UtcNow.ToFileTimeUtc();
                SnapshotReady?.Invoke(update);
            }
        }

        // "ntdll!TppWorkerThread": a thread's start function, without template arguments.
        static string StartName(SymbolResolver symbols, ulong address)
        {
            var symbol = symbols.Resolve(address);
            // Without ntdll's symbols its thread function is named after the nearest export
            // (TpCallbackMayRunLong); a thread starting in ntdll is one of the OS's thread pool.
            if (string.Equals(symbol.Module, "ntdll", StringComparison.OrdinalIgnoreCase))
                return "ntdll thread pool worker";
            if (!symbol.Resolved)
                return symbol.Module != "?" ? symbol.Module : $"0x{address:X}";
            // An OS function the program's import table points to ThreadInsight's hook of.
            int hook = symbol.Name.IndexOf("::hook_", StringComparison.Ordinal);
            if (string.Equals(symbol.Module, "ThreadInsightRuntime", StringComparison.OrdinalIgnoreCase) && hook >= 0)
                return symbol.Name.Substring(hook + "::hook_".Length);
            int template = symbol.Name.IndexOf('<');
            return symbol.Module + "!" + (template > 0 ? symbol.Name.Substring(0, template) : symbol.Name);
        }

        // DbgHelp is single-threaded: one session's poll thread uses it at a time (a new attach waits
        // until the previous session's thread, stopping, has left it).
        static readonly object DbgHelpGate = new object();

        void Run()
        {
            // Ended before its turn came: it has changed nothing in the program, and leaves at once. (It waited on: the turn
            // may go to a later session first, and this one kept its program, the hooks awake, as long as that one ran.)
            while (!Monitor.TryEnter(DbgHelpGate, 50))
                if (_stop)
                {
                    EndRun();
                    return;
                }
            // The gate is held until the close is done too: closing the block switches the
            // program's recording off, and after the gate a new session (the same program attached
            // again) may have switched it on.
            try
            {
                RunSession();
                EndRun();
            }
            finally
            {
                Monitor.Exit(DbgHelpGate);
            }
        }

        // On the poll thread, its last step. Ended by itself (an update failed): what End finds done is closed by it.
        void EndRun()
        {
            bool close;
            lock (_closeLock)
            {
                _runEnded = true;
                close = _closeWhenRunEnds;
            }
            if (close)
                Close();
        }

        void RunSession()
        {
            OsBlock? os = null;
            try
            {
                if (_stop)
                    return; // detached while it waited for the gate
                // A program that records since its start (a viewer waited for it): read its rings
                // from now on, before the symbols are loaded, so its start is not lost.
                bool early = _block.Recording && _recordEvents;
                os = OsBlock.TryOpen(_block.Pid);
                // The threads announce the frames they are in again, to this session: now, when the one before is closed (it
                // read the announcements itself, as it still recorded). Asked for also without a reset: a runtime that saw
                // no moment without a viewer makes no new stacks by itself.
                if (_again)
                    _block.SignalRewake();
                if (_reset)
                    os?.ClearMuted();
                lock (_eventsLock)
                {
                    _published = os; // before recording starts (SetRecording publishes the positions)
                    Unpublish();     // a viewer before this one (ended without saying so): its positions are not ours
                }
                _os = early ? os : null; // the drainer mutes hot code until the first analysis
                _burstOs = os;           // and in a burst after it (attached or not)
                if (_os != null)
                    MuteEarly(_os); // the counts while the program waits at its start: the first look's baseline
                // The symbols first, while the program waits at its start (30 s at most): then its first
                // analysis, which mutes the hot code, comes soon after it goes on (it came after the
                // symbols, seconds later; meanwhile Eigen's Debug start overflowed the rings).
                using var symbols = new SymbolResolver(_block.Pid);
                double symbolsMs = 0;
                (uint, ulong) mainThread = default;
                if (early)
                {
                    var loading = Stopwatch.StartNew();
                    symbols.Preload();
                    mainThread = (QuietThreads.First(_block.Pid), symbols.ProgramMain());
                    symbolsMs = loading.Elapsed.TotalMilliseconds;
                }
                if (_stop)
                    return; // detached meanwhile (a large program: seconds)
                if (early)
                {
                    // Not shallower than the runtime started with (48): set to 16 here, a program of a few ms
                    // was recorded 16 deep, whatever the runtime did (the viewer sets the depth it needs once it knows the waits).
                    RecordingAvailable = SetRecording(true, Math.Max(InitialRecordDepth, _block.RecordingDepth));
                    // How long the program waited at its start for this reader (30 s at most, then it went on; a program
                    // no viewer took went on sooner and recorded without a reader).
                    if (Tsc.Now is ulong now && now > _block.StartTsc)
                        StartNote = $"recorded from the program's start; the viewer read it {(now - _block.StartTsc) / _block.TscPerSecond * 1e3:0} ms after its first call" +
                            $" (loading the symbols: {symbolsMs:0} ms)" +
                            (SharedBlock.WaitsForViewer(_block.Pid) ? "" : " (it did not wait so long: its start may be lost)");
                }
                else
                    StartNote = "attached to a running program: its calls before the attach are not recorded";
                lock (_eventsLock)
                    _names = os;
                if (early && os != null)
                {
                    _holdOs = os; // before the program goes on (it waits at its first call)
                    os.SetHold(true);
                }
                _drainer.Start();
                _claim.LetGoOn(); // the program waits at its first call until now
                using (var tap = new RecordTap(symbols, os, _block.ReadEndedSlot))
                {
                    // The model asks the process through the tap: a recording keeps the answers.
                    var model = new LiveModel(_block.TscPerSecond, _block.StartTsc, _block.StartFiletime) { StartNote = StartNote };
                    model.Os = os != null ? tap : null;
                    FlowAnalysis.StartedByWindows = thread => QuietThreads.StartedByWindows(Pid, thread);
                    model.EndedSlotEdges = tap.EndedSlotEdges;
                    model.EndedSlot = tap.EndedSlot;
                    model.TakeEndedFinals = _block.TakeFinals;
                    bool exited = false, recording = _recording;
                    uint depth = InitialRecordDepth;
                    // The lowest depth the events were recorded to (the runtime's start depth, then the ones set):
                    // a call deeper than it may have calls that were not recorded.
                    uint minDepth = _block.RecordingDepth is uint started && started > 0 ? started : uint.MaxValue;
                    if (minDepth != uint.MaxValue)
                        model.NoteRecordDepth(0, (int)minDepth); // since the program's start
                    if (early)
                        model.MainThread = mainThread;
                    int updates = 0, afterExit = 0;
                    bool namesTaken = false; // after its end: all names looked up, its files closed
                    bool behind = false; // events still wait after the last take
                    var lastWork = new double[UsualOf]; // ms, while recording; 0 until there were that many: no pause but IntervalMs
                    int recordedUpdates = 0;
                    Stopwatch? quietClock = null;
                    IReadOnlyList<string> quiet = Array.Empty<string>();
                    while (!_stop)
                    {
                        if (!exited && (_watch?.HasExited ?? HasExited(_block.Pid)))
                        {
                            exited = true;
                            _programEnded = true;
                            Exit = _watch?.Exit() ?? new ProcessExit(null, DateTime.Now);
                        }
                        // Recording starts after two analysed snapshots: by then the depth of the waits
                        // and the hot functions are known (muted below). Before, the first analysis
                        // (symbols of every function) takes seconds, and hot code would overflow the
                        // rings meanwhile.
                        if (_recordEvents != recording && !exited && (updates >= 2 || !_recordEvents))
                        {
                            depth = RecordDepth(model);
                            RecordingAvailable = SetRecording(_recordEvents, depth);
                            recording = _recordEvents && RecordingAvailable;
                            if (recording)
                            {
                                minDepth = Math.Min(minDepth, depth);
                                model.NoteRecordDepth(Tsc.Now ?? 0, (int)depth);
                            }
                        }
                        if (recording && RecordDepth(model) != depth)
                        {
                            depth = RecordDepth(model);
                            _block.SetRecordingDepth(depth);
                            minDepth = Math.Min(minDepth, depth);
                            model.NoteRecordDepth(Tsc.Now ?? 0, (int)depth);
                        }
                        os?.ReadMuted(); // what the runtime muted by itself since the last update
                        var held = Stopwatch.StartNew();
                        while (!_stop && !exited && DateTime.UtcNow.Ticks < Interlocked.Read(ref HoldUntilTicks) && held.ElapsedMilliseconds < MaxHoldMs)
                            Thread.Sleep(20);
                        // The moment the events were read: what the call tree shows is the state then (the update below may
                        // take a while; waits must not grow by that time). Behind (events still waiting): the moment of the
                        // last read taken, not now: else a call whose return waits would look as if it still ran.
                        var work = Stopwatch.StartNew(); // this update's own time (PaceFactor)
                        uint slotsUsed = _block.SlotsUsed; // before its reads
                        long readAt = DateTime.UtcNow.ToFileTimeUtc();
                        ulong readTsc = Tsc.Now ?? 0, completeTo = 0, allReadTo = 0;
                        List<SlotEvents>? events = null;
                        behind = false;
                        if (recording)
                            using (Perf.Time("poll: take events"))
                                (events, readAt, readTsc, behind, completeTo, allReadTo) = TakeEvents();
                        if (Exit != null && !behind)
                        {
                            // Ended (and all its events taken): its state is that of its end, however long the view stays open.
                            readAt = Exit.Time.ToUniversalTime().ToFileTimeUtc();
                            readTsc = 0;
                        }
                        using (Perf.Time("poll: check modules"))
                            symbols.CheckModules(); // a DLL unloaded, or another one where it was (once a second)
                        BlockSnapshot snapshot;
                        using (Perf.Time("poll: read pair tables"))
                            snapshot = _block.Read();
                        using (Perf.Time("poll: os refresh"))
                            os?.Refresh(); // after the edges: every handle an edge names is in the table by now
                        model.SplitThreads = SplitThreads; // before the details: a call's own box sets those first, then a new list here
                        model.DetailThreads = DetailThreads;
                        // The last update after the end has the trees of all kinds: no update comes after
                        // it, and a kind chosen later had nothing to show.
                        model.ShownKinds = exited && afterExit == 2 ? null : ShownKinds;
                        model.RecordDepth = recording ? (int)depth : int.MaxValue;
                        model.MinRecordDepth = recording ? (int)Math.Min(minDepth, depth) : int.MaxValue;
                        ApplyRecord(tap, model);
                        tap.BeginUpdate();
                        using (Perf.Time("poll: recording: copy the events"))
                            _writer?.TakeEvents(events); // as read: the update changes them
                        ModelSnapshot update;
                        var modelClock = Stopwatch.StartNew();
                        // Ended and all its events read: every function it called is known. Their names now, then its files are
                        // closed: a large program's last updates (seconds each) held its .pdb, and its next build failed.
                        if (exited && !namesTaken && WaitingFunctions() is HashSet<ulong> waiting)
                        {
                            namesTaken = true;
                            model.NameBeforeEnd = waiting;
                            model.NamesTaken = symbols.ReleaseFiles;
                        }
                        // The program's threads (once a second): before the update, which tells the ended ones by them.
                        bool threadsRead = !exited && (quietClock == null || quietClock.Elapsed.TotalSeconds >= 1);
                        if (threadsRead)
                        {
                            var threads = QuietThreads.Of(_block.Pid);
                            model.RunningThreads = threads.Count > 0 ? new HashSet<uint>(threads) : null;
                            quietClock = Stopwatch.StartNew();
                        }
                        using (Perf.Time("poll: model update"))
                            update = model.Update(snapshot, tap, exited, events, readAt, readTsc, completeTo, allReadTo);
                        if (events != null && updates > 0)
                        {
                            _lastOverheadSeconds = Math.Max(0, modelClock.Elapsed.TotalSeconds - model.LastStoryMs / 1000);
                            long taken = events.Sum(e => (long)e.Events.Length);
                            if (behind && taken >= MinTake) // all it can do: only while behind (else it waited for events)
                            {
                                double perSecond = taken / Math.Max(0.001, work.Elapsed.TotalSeconds);
                                _analysedPerSecond = _analysedPerSecond <= 0 ? perSecond : _analysedPerSecond * 0.5 + perSecond * 0.5;
                            }
                        }
                        // The threads without recorded calls: no page showed them.
                        if (threadsRead && model.RunningThreads != null)
                        {
                            var recorded = new HashSet<uint>(snapshot.Slots.Values.Select(v => v.ThreadId).Where(id => id != 0));
                            quiet = QuietThreads.Describe(_block.Pid, model.RunningThreads, recorded, a => StartName(symbols, a));
                        }
                        update.QuietThreads = quiet;
                        using (Perf.Time("poll: recording: write the update"))
                            _writer?.WriteUpdate(tap, snapshot, exited, readAt, readTsc, model.RecordDepth, quiet, Exit);
                        if (events != null && updates > 0) // not the first: it loads the symbols
                            // By the story's own time: an update also goes over all pairs of all threads (MariaDB: 420,000,
                            // over a second), whatever its events.
                            Measured(events.Sum(e => (long)e.Events.Length), model.LastStoryMs);
                        if (update.Story != StoryView.Off)
                        {
                            update.Story.BehindMs = behind ? (DateTime.UtcNow.ToFileTimeUtc() - readAt) / 1e4 : 0;
                            update.Story.EventsWaiting = EventsWaiting;
                        }
                        if (recording)
                            lastWork[recordedUpdates++ % UsualOf] = work.Elapsed.TotalMilliseconds;
                        updates++;
                        if (_recordEvents && os != null && !NoMute)
                            lock (_muteLock)
                                os.Mute(model.AddressesNow(model.HotFunctions)); // where they are now (a DLL loaded again elsewhere)
                        // The first update has no time between snapshots: no hot functions known yet.
                        // Until the second, the drainer mutes early and the threads wait for it.
                        if (updates >= 2)
                            _analysed = true;
                        using (Perf.Time("poll: snapshot ready (to the window)"))
                            update.HandedAt = DateTime.UtcNow.ToFileTimeUtc();
                            SnapshotReady?.Invoke(update);
                        // After the end: a few more reads for the last events (all waiting ones taken), then the state stays.
                        if (exited && !behind && ++afterExit >= 3)
                        {
                            _writer?.Dispose(); // the end is in it: the recording is complete
                            _writer = null;
                            // Events still held for their thread's kind: counted now (start-up only, or left out), on a
                            // last page (they were in no count at the end).
                            if (model.HeldEvents > 0)
                            {
                                model.FinishHeld();
                                var settled = model.Update(snapshot, tap, true, Array.Empty<SlotEvents>(), readAt, 0, ulong.MaxValue);
                                settled.QuietThreads = quiet;
                                settled.HandedAt = DateTime.UtcNow.ToFileTimeUtc();
                                SnapshotReady?.Invoke(settled);
                            }
                            symbols.ReleaseFiles(); // if not yet (events that could not be read)
                            ServeAfterEnd(model, tap, snapshot, readAt, quiet);
                            break;
                        }
                        // Quiet: hardly any events (an idle server still has a few a second: MariaDB's background threads) and calls. Few
                        // events alone are not quiet: its functions may all be muted, their calls only counted.
                        bool idle = (events == null || events.Sum(e => (long)e.Events.Length) < WakeEvents) && !model.HeldLately &&
                            update.TotalRate < QuietCallsPerSecond;
                        double usual = lastWork.Min();
                        Volatile.Write(ref _updateEveryMs, recording && !exited ? UpdateEvery(usual, behind, update.TotalRate) : 0);
                        if (!behind) // behind: the next update at once
                        {
                            // Paced only while recording (before, the first updates start it: not later) and not after the
                            // program's end (its last updates come soon). In steps: a detach or the program's end is seen soon.
                            double pause = !recording || exited ? IntervalMs
                                : Math.Max(IntervalMs, Pause(usual, idle));
                            for (var paused = Stopwatch.StartNew(); !_stop && paused.Elapsed.TotalMilliseconds < pause;)
                            {
                                if (paused.Elapsed.TotalMilliseconds >= IntervalMs &&
                                    (!exited && (_watch?.HasExited ?? HasExited(_block.Pid)) || // ended: its end at once
                                     idle && EventsWaiting >= WakeEvents || // quiet, and the program works again: its page at once
                                     idle && paused.Elapsed.TotalMilliseconds >= PaceFactor * usual && _block.SlotsUsed != slotsUsed || // a new thread
                                     !DetailThreads.All(model.DetailThreads.Contains) || // a thread picked: its own counts at once
                                     !ReferenceEquals(SplitThreads, model.SplitThreads))) // a thread moved to its own box or back: at once
                                    break;
                                Thread.Sleep((int)Math.Min(100, Math.Max(1, pause - paused.Elapsed.TotalMilliseconds)));
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Failed?.Invoke(e);
            }
            finally
            {
                // Failed before the program was told to go on: it stood at its first call for the whole 30 s, as the
                // session still holds its claim. Told already: nothing happens.
                _claim.LetGoOn();
                try
                {
                    _writer?.Dispose(); // what was recorded stays readable
                }
                catch (IOException)
                {
                }
                _writer = null;
                _closing = true;
                _analysed = true; // the drainer no longer mutes (the OS block is closed now)
                // Also after a failed update (an error shown, the session not detached): the program
                // stops recording and the drainer stops reading (they went on, for nothing).
                try
                {
                    SetRecording(false, 0);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ObjectDisposedException)
                {
                }
                // Also after a failed update (it left the start hold on, and the drainer reading the
                // naming log of a closed block): let go of both, then close the OS block.
                lock (_eventsLock)
                {
                    ReleaseHold();
                    _names = null;
                    Unpublish(); // no longer reading: the runtime stops looking at the positions
                    _published = null;
                }
                lock (_muteLock)
                {
                    _os = null;
                    _burstOs = null;
                    os?.Dispose();
                }
            }
        }

        // Record only a few levels below the deepest wait call: deeper calls (e.g. every std::string
        // helper in a Debug build) would overflow the rings and lose wake-ups. Before the story has
        // seen a wait call, the depth estimated from the call graph is used.
        uint RecordDepth(LiveModel model) => (uint)_extraDepth + BaseRecordDepth(model);

        // The deeper of: the waits the story has seen, and the call graph's estimate (which also
        // covers callbacks from library loops, deeper than the wait).
        static uint BaseRecordDepth(LiveModel model) =>
            model.StoryWaitDepth > 0 || model.EstimatedWaitDepth > 0
                ? (uint)Math.Max(model.StoryWaitDepth, model.EstimatedWaitDepth) + 3
                : InitialRecordDepth;

        static bool HasExited(int pid)
        {
            try
            {
                using (var p = Process.GetProcessById(pid))
                    return p.HasExited;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        // The poll thread ended (it no longer uses the block or DbgHelp), and whether the session was
        // ended while it still ran (it closes the session then).
        readonly object _closeLock = new object();
        volatile bool _runEnded; // also ends the drainer
        bool _closeWhenRunEnds, _ending; // under _closeLock
        readonly ManualResetEventSlim _closed = new ManualResetEventSlim(false);

        // The sessions that end (End) and are not closed yet; and the programs this viewer has had.
        static readonly HashSet<LiveSession> s_ending = new HashSet<LiveSession>();
        static readonly HashSet<int> s_hadBefore = new HashSet<int>();

        /// <summary>
        /// Ends the session without waiting for it: the window goes on at once. An update or a symbol load that runs is
        /// finished first (up to seconds in a large program), then its own thread switches the program's recording off and
        /// closes it. A new session, also of the same program, waits for that on its own thread (DbgHelpGate).
        /// </summary>
        public void End()
        {
            _claim.LetGoOn(); // at its start still (its symbols being loaded): not any longer for this session
            _stop = true;
            lock (_closeLock)
            {
                if (_ending)
                    return;
                _ending = true;
                lock (s_ending)
                    s_ending.Add(this);
                if (!_runEnded)
                {
                    _closeWhenRunEnds = true;
                    return;
                }
            }
            ThreadPool.QueueUserWorkItem(_ => Close()); // its thread has ended (an update failed); this may wait for the drainer
        }

        /// <summary>Waits until all sessions ended so far are closed: their recordings are complete, their programs no longer
        /// record. At the viewer's end: its process must not go before. False: not done in this time.</summary>
        public static bool WaitForEnding(int milliseconds)
        {
            LiveSession[] ending;
            lock (s_ending)
                ending = s_ending.ToArray();
            var clock = Stopwatch.StartNew();
            return ending.All(s => s._closed.Wait((int)Math.Max(0, milliseconds - clock.ElapsedMilliseconds)));
        }

        /// <summary>Ends the session and waits until it is closed, 7 s at most.</summary>
        public void Dispose()
        {
            End();
            _closed.Wait(7000);
        }

        // The block is closed only when the drainer no longer reads it. It reads the pairs outside the events lock
        // (MuteEarly), and the close went on after a join that timed out: the memory unmapped under its read, the viewer
        // ended. Still in a read after 5 s: it closes the block when it ends.
        void Close()
        {
            bool drainerDone = !_drainer.IsAlive || _drainer.Join(5000);
            lock (_closeLock)
            {
                if (!drainerDone && !_drainEnded)
                {
                    _closeWhenDrainEnds = true;
                    return;
                }
            }
            CloseBlock();
        }
        bool _drainEnded, _closeWhenDrainEnds; // under _closeLock

        // Once, whoever comes first: the poll thread, the drainer or End's own.
        void CloseBlock()
        {
            if (Interlocked.Exchange(ref _blockClosed, 1) != 0)
                return;
            try
            {
                lock (_eventsLock) // not while a late poll reads the rings
                    _block.Dispose();
            }
            finally
            {
                try
                {
                    _claim.Dispose(); // nothing of this session writes any more: another viewer may have the program, else its hooks go to sleep
                }
                finally
                {
                    _watch?.Dispose(); // after it: the process id is not given to another program as long as this is open
                    lock (s_ending)
                        s_ending.Remove(this);
                    _closed.Set();
                }
            }
        }
        int _blockClosed;
    }
}
