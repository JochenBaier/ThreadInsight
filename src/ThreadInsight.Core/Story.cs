// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    /// <summary>The recorded calls of a snapshot: per thread, its call tree.</summary>
    public sealed class StoryView
    {
        public StoryView(bool recording, ulong lostEvents)
        {
            Recording = recording;
            LostEvents = lostEvents;
        }

        public static readonly StoryView Off = new StoryView(false, 0);

        public bool Recording { get; }
        public ulong LostEvents { get; }                      // events overwritten before they were read
        public double UpdateMs { get; internal set; }          // from reading the events to the call trees, for the dump
        public string Timing { get; internal set; } = "";      // ... in parts, for the dump
        /// <summary>How far the page is behind the program (ms): events read but not taken yet (0: none waiting).</summary>
        public double BehindMs { get; internal set; }
        /// <summary>Events read and waiting to be taken by an update.</summary>
        public long EventsWaiting { get; internal set; }
        /// <summary>Events left out: their thread's kind was not known when they were processed (StoryBuilder.Process).</summary>
        public ulong UnknownKindEvents { get; internal set; }
        /// <summary>Events of threads that ran only start-up code: no kind, by design (StoryBuilder.StartupOnlyEvents).</summary>
        public ulong StartupOnlyEvents { get; internal set; }
        /// <summary>Events held for their thread's kind (StoryBuilder.HeldEvents): not in a tree yet.</summary>
        public long HeldEvents { get; internal set; }
        /// <summary>Signals and waits read too late to tell who woke whom (StoryBuilder.WakesTooLate).</summary>
        public long WakesTooLate { get; internal set; }
        /// <summary>Names shown that changed, one after the other: a function told apart from another of its name ("Poll" ->
        /// "Poll [legacy]"), or named once its module's symbols loaded; or the threads of a kind named after another function
        /// (Threads). What a view keeps by name goes to the new one, each change once: the old name can come again, for others.
        /// The last ones; Renames counts all.</summary>
        public IReadOnlyList<(string Old, string Now, bool Threads)> Renamed { get; internal set; } = Array.Empty<(string, string, bool)>();
        /// <summary>How many renames there were in all, the last of Renamed included.</summary>
        public long Renames { get; internal set; }
        public double ClockErrorMs { get; internal set; }      // the wall clock on the events' clock minus that clock (NaN: not known)
        public DateTime? StateAt { get; internal set; }        // the moment the trees show (local time; the events' clock, as WaitingSince)
        public IReadOnlyList<(string Function, ulong Events)> TopRecorded { get; internal set; } = Array.Empty<(string, ulong)>(); // most events, for the dump
        /// <summary>The functions that wrote the most events so far (what fills the rings), most first.</summary>
        public IReadOnlyList<(string Function, bool Library, bool Os, ulong Events)> TopEvents { get; internal set; } = Array.Empty<(string, bool, bool, ulong)>();
        /// <summary>How the recording began: from the program's start, and how long it waited for the viewer.</summary>
        public string? StartNote { get; internal set; }
        /// <summary>Functions muted (too hot to record), of at most MutedMax.</summary>
        public int Muted { get; internal set; }
        public int MutedMax { get; internal set; }
        /// <summary>Events lost so far per thread kind (whose rings overflowed).</summary>
        public IReadOnlyDictionary<string, ulong> LostByKind { get; internal set; } = new Dictionary<string, ulong>();
        public IReadOnlyList<ThreadCallTree> CallTrees { get; internal set; } = Array.Empty<ThreadCallTree>(); // per thread kind, from its entry
        public IReadOnlyList<CallTreeLink> CallTreeLinks { get; internal set; } = Array.Empty<CallTreeLink>();
        /// <summary>The program's modules in the order they were loaded (the exe first), by file name ("dbclient.dll").</summary>
        public IReadOnlyList<string> ModuleOrder { get; internal set; } = Array.Empty<string>();
        /// <summary>The start-up code of threads that ran nothing else (a DLL's global objects, made when a program without
        /// ThreadInsight of its own loads it): they have no kind and no tree. The outermost calls.</summary>
        public IReadOnlyList<CallTreeNode> StartupCalls { get; internal set; } = Array.Empty<CallTreeNode>();
        /// <summary>Which thread started which (CreateThread): thread id -> who started it, where.</summary>
        public IReadOnlyDictionary<uint, ThreadStart> ThreadStarts { get; internal set; } = new Dictionary<uint, ThreadStart>();
        /// <summary>The threads the program has (one never recorded: up to a second ago; null: not known).</summary>
        public HashSet<uint>? RunningThreads { get; internal set; }
        /// <summary>The thread is not there any more.</summary>
        public bool HasEnded(uint thread) => RunningThreads != null && !RunningThreads.Contains(thread);
        /// <summary>The program's main thread as long as it runs only the code before main (0: main runs, or not known), and its
        /// kind (null: not known yet, main has no hooks).</summary>
        public (uint Thread, string? Kind) Starting { get; internal set; }
        /// <summary>Calls per second of each thread kind (all its threads, library calls too): they add up to ModelSnapshot.TotalRate.</summary>
        public IReadOnlyDictionary<string, double> CallRates { get; internal set; } = new Dictionary<string, double>();
    }

    /// <summary>Who started a thread: its thread id, and the own function it was in ("Archiver::Archiver").</summary>
    public sealed class ThreadStart
    {
        public uint Creator { get; internal set; }
        public string? Site { get; internal set; } // null: not known (no own function on its stack then)
        public bool Loading { get; internal set; } // started in a DLL's initialization (DllMain, global objects): by the module loader
        /// <summary>The kind the creator was last shown as, also after its end (null: it made no recorded call).</summary>
        public string? CreatorKind { get; internal set; }
    }

    /// <summary>
    /// Reads the call events of all threads: per thread, the calls are rebuilt from enter/exit events
    /// (by depth, so calls an exception skipped don't break it) into its call tree (CallTree.cs).
    /// OS signals (SetEvent, WakeConditionVariable, PostMessage) are collected first, so a wait that
    /// ends can find the thread that ended it even when that thread's events come later in the batch.
    /// </summary>
    internal sealed partial class StoryBuilder
    {
        // Functions not recorded because they are called too often, by their callers: named in the
        // call trees, so the time of a call is not left unexplained.
        IReadOnlyDictionary<ulong, List<ulong>> _mutedCallees = new Dictionary<ulong, List<ulong>>();
        public void SetMutedCallees(IReadOnlyDictionary<ulong, List<ulong>> mutedCallees) => _mutedCallees = mutedCallees;
        IReadOnlyDictionary<ulong, List<(ulong Callee, long Count)>> _pairCallees = new Dictionary<ulong, List<(ulong, long)>>();
        public void SetPairCallees(IReadOnlyDictionary<ulong, List<(ulong Callee, long Count)>> pairCallees)
        {
            _pairCallees = pairCallees;
            _ways.Clear();
        }
        /// <summary>The lowest depth events were recorded to since the start (a call deeper may have calls not recorded).</summary>
        public int MinRecordDepth { get; set; } = int.MaxValue;
        // The recording depth over time (from tsc on): whether a call's own calls were recorded when it was made.
        readonly List<(ulong Tsc, int Depth)> _depthHistory = new List<(ulong, int)>();
        public void NoteRecordDepth(ulong tsc, int depth)
        {
            if (_depthHistory.Count == 0 || _depthHistory[_depthHistory.Count - 1].Depth != depth)
                _depthHistory.Add((tsc, depth));
        }
        int DepthAt(ulong tsc)
        {
            int depth = int.MaxValue;
            foreach (var (at, d) in _depthHistory)
                if (at <= tsc)
                    depth = d;
                else
                    break;
            return depth;
        }
        // Whether the depth went deeper than this after tsc (a call's calls not recorded then would be now).
        bool RaisedAfter(ulong tsc, int depth)
        {
            foreach (var (at, d) in _depthHistory)
                if (at > tsc && d > depth)
                    return true;
            return false;
        }
        // Not-recorded rows made in this update: a guard (a big program's start-up code, recorded 16 deep).
        int _unrecordedRows;
        const int MaxUnrecordedRows = 2000;

        /// <summary>Calls are recorded down to this depth (set by the session): deeper ones are unknown.</summary>
        public int RecordDepth { get; set; } = int.MaxValue;

        sealed class SlotState
        {
            public ulong LastAsk;       // the thread last wrote, connected or signalled at this time
            public ulong LastAskObject; // ... to this handle
            public ulong LastWaitEnd;   // ... and last returned from waiting at this time
            public bool WaitIsAnswer;   // the wait it is in now (or was in last) answers its own request
            public Dictionary<ulong, int> AskedAndWaited = new Dictionary<ulong, int>(); // per OS wait function: how often the thread asked, then waited there
        }

        readonly double _tscPerSecond;
        readonly ulong _startTsc, _startFiletime;
        readonly Dictionary<int, SlotState> _slots = new Dictionary<int, SlotState>();
        // Events of a thread whose kind was not known when they came (per slot and generation): processed when it is.
        // Gaps: the indexes in Events where a gap (lost events) came before: a call after it is not inside the calls before.
        readonly Dictionary<(int Slot, uint Generation), (List<RawEvent> Events, List<int> Gaps, uint ThreadId, int Updates)> _undecided =
            new Dictionary<(int, uint), (List<RawEvent>, List<int>, uint, int)>();

        // A thread's kind from its events (no snapshot had it): its caller -> callee pairs counted as the events come, by a
        // stack that follows the calls and their returns and starts again after a gap, then named as the analysis names a
        // thread (FlowAnalysis.KindOf). Without the returns and the gaps, a call after a gap was taken for a call inside an
        // initializer before it (no kind found); the events were copied into lists for it.
        sealed class KindGuess
        {
            readonly Dictionary<(ulong Caller, ulong Callee), ulong> _counts = new Dictionary<(ulong, ulong), ulong>();
            readonly List<(int Depth, ulong Function)> _stack = new List<(int, ulong)>();
            public void Gap() => _stack.Clear();
            public void Add(in RawEvent e)
            {
                if (e.IsNewThread)
                    return;
                if (e.IsExit)
                {
                    while (_stack.Count > 0 && _stack[_stack.Count - 1].Depth > e.Depth)
                        _stack.RemoveAt(_stack.Count - 1);
                    if (_stack.Count > 0 && _stack[_stack.Count - 1].Depth == e.Depth)
                        _stack.RemoveAt(_stack.Count - 1);
                    return;
                }
                while (_stack.Count > 0 && _stack[_stack.Count - 1].Depth >= e.Depth)
                    _stack.RemoveAt(_stack.Count - 1);
                var pair = (_stack.Count > 0 ? _stack[_stack.Count - 1].Function : 0UL, e.Function);
                _counts[pair] = (_counts.TryGetValue(pair, out ulong n) ? n : 0) + 1;
                _stack.Add((e.Depth, e.Function));
            }
            public void AddAll(List<RawEvent> events, List<int> gaps)
            {
                int next = 0;
                for (int i = 0; i < events.Count; i++)
                {
                    while (next < gaps.Count && gaps[next] <= i)
                    {
                        if (gaps[next] == i)
                            Gap();
                        next++;
                    }
                    Add(events[i]);
                }
                if (next < gaps.Count && gaps[gaps.Count - 1] >= events.Count)
                    Gap(); // a gap after the last of them (a read of lost events only came last)
            }
            public string? Kind(int slot, uint threadId, Func<ulong, FunctionInfo> function) => _counts.Count == 0 ? null :
                FlowAnalysis.KindOf(_counts.Select(kv => new SlotEdge(FlowAnalysis.NoSlot + slot, threadId, new RawEdge { Caller = kv.Key.Caller, Callee = kv.Key.Callee, Count = kv.Value })).ToList(), function);
        }
        int _undecidedCount;
        const int MaxUndecided = 65536;

        /// <summary>The slots whose thread ran only start-up code so far, by its pairs (read after the events): not named after a
        /// function of its events that seems to be its first (a read starts inside an initializer: "Maps::loadTile").</summary>
        public HashSet<int> StartupSlots { get; set; } = new HashSet<int>();

        /// <summary>Events held for their thread's kind now (not yet in a tree, nor counted as left out).</summary>
        public int HeldEvents => _undecidedCount;
        /// <summary>... of a thread that came lately: its kind is soon known. Held for longer: a thread that runs only start-up code.</summary>
        public bool HeldLately => _undecided.Values.Any(h => h.Updates < 5);

        // Held events that never got a kind: of a thread that ran only start-up code (an initializer, and what it calls:
        // all of them inside one), or left out. By names alone an initializer's callees counted as left out.
        // Held events with their gaps, as reads of their own: what comes after a gap is not inside the calls before it (given
        // in one piece, the worker's calls hung below the initializer before the gap). A gap after the last one too.
        static IEnumerable<SlotEvents> Pieces(int slot, uint generation, List<RawEvent> events, List<int> gaps, uint threadId)
        {
            int from = 0;
            for (int i = 0; i <= gaps.Count; i++)
            {
                int to = i < gaps.Count ? gaps[i] : events.Count;
                yield return new SlotEvents(slot, threadId, events.GetRange(from, to - from).ToArray(), 0, generation) { GapBefore = i > 0 };
                from = to;
            }
        }

        // The slot's thread made calls that are in no list (lost, or no room to hold them): what is held next is not inside
        // the calls held before.
        void GapInHeld(int slot, uint generation)
        {
            if (_undecided.TryGetValue((slot, generation), out var held) && held.Events.Count > 0 &&
                (held.Gaps.Count == 0 || held.Gaps[held.Gaps.Count - 1] != held.Events.Count))
                held.Gaps.Add(held.Events.Count);
        }

        void GiveUp(List<RawEvent> events, List<int> gaps, Func<ulong, FunctionInfo>? function = null, (int Slot, uint Generation)? goesOn = null)
        {
            function ??= _lastFunction;
            if (function != null && OnlyStartup(events, gaps, function))
            {
                StartupOnlyEvents += (ulong)events.Count;
                KeepStartup(events, gaps, function, goesOn);
            }
            else
                UnknownKindEvents += (ulong)events.Count;
        }

        // What held events left out signalled: it can have ended a wait all the same (an earlier signal, another thread's, was
        // taken for its waker). over: the slot has another thread now, whose own open signal stays.
        void NoteSignalsOf(int slot, uint generation, List<RawEvent> events, List<int> gaps, Func<ulong, FunctionInfo> function, bool over)
        {
            _openSignals.TryGetValue(slot, out var others);
            if (over)
                _openSignals.Remove(slot);
            int gap = 0;
            for (int i = 0; i < events.Count; i++)
            {
                for (; gap < gaps.Count && gaps[gap] <= i; gap++)
                    SignalNotSeenReturning(slot);
                if (!events[i].IsNewThread)
                    NoteSignal(slot, generation, events[i], function(events[i].Function));
            }
            if (!over)
                return;
            SignalNotSeenReturning(slot);
            if (others != null)
                _openSignals[slot] = others;
        }

        static bool OnlyStartup(List<RawEvent> events, List<int> gaps, Func<ulong, FunctionInfo> function)
        {
            var frames = new List<(int Depth, bool Startup)>();
            for (int i = 0; i < events.Count; i++)
            {
                var e = events[i];
                if (gaps.Contains(i))
                    frames.Clear(); // after a gap: not inside the calls before it
                if (e.IsNewThread)
                    continue;
                if (!e.IsExit)
                {
                    while (frames.Count > 0 && frames[frames.Count - 1].Depth >= e.Depth)
                        frames.RemoveAt(frames.Count - 1);
                    bool startup = frames.Any(f => f.Startup) || FlowAnalysis.IsStartup(function(e.Function).Display);
                    if (!startup)
                        return false;
                    frames.Add((e.Depth, true));
                    continue;
                }
                while (frames.Count > 0 && frames[frames.Count - 1].Depth > e.Depth)
                    frames.RemoveAt(frames.Count - 1);
                if (frames.Count > 0 && frames[frames.Count - 1].Depth == e.Depth)
                    frames.RemoveAt(frames.Count - 1); // its own call's return: inside start-up code (entered so)
                else if (!frames.Any(f => f.Startup) && !FlowAnalysis.IsStartup(function(e.Function).Display))
                    return false;
            }
            return true;
        }

        /// <summary>The end (the program exited, all its events taken): the events still held for a kind are settled
        /// (start-up only, or left out). Kept, they were in no count: the last page said nothing was left out.
        /// </summary>
        public void FinishHeld()
        {
            foreach (var held in _undecided.Values)
                GiveUp(held.Events, held.Gaps);
            _undecided.Clear();
            _startupOpen.Clear();
            _heldWakes.Clear();
            _undecidedCount = 0;
        }
        Func<ulong, FunctionInfo>? _lastFunction;

        public StoryBuilder(double tscPerSecond, ulong startTsc, ulong startFiletime)
        {
            _tscPerSecond = tscPerSecond;
            _startTsc = startTsc;
            _startFiletime = startFiletime;
        }

        public ulong LostEvents { get; private set; }

        /// <summary>Events left out so far because their thread's kind was not known (a thread that came and went between
        /// two updates, its slot taken by another since): counted, so none goes unnoticed.</summary>
        public ulong UnknownKindEvents { get; private set; }
        /// <summary>Events of threads that ran only start-up code (a thread_local's initializer): no kind, by design (not
        /// named after start-up code); not lost.</summary>
        public ulong StartupOnlyEvents { get; private set; }

        // Events read per function: which functions fill the rings (diagnostics).
        readonly Dictionary<ulong, ulong> _eventCounts = new Dictionary<ulong, ulong>();

        // Within a Process: the functions' infos by a small table, and the events counted per function there, added to
        // _eventCounts when another function takes the place or at the end (per event a delegate call and three dictionary
        // lookups took 1.2 s of 8 for MariaDB's 20 million events). Emptied after each Process: an info can be replaced
        // between updates (a name resolved later).
        const int InfoBits = 12;
        readonly ulong[] _infoKeys = new ulong[1 << InfoBits];
        readonly FunctionInfo?[] _infos = new FunctionInfo?[1 << InfoBits];
        readonly ulong[] _infoEvents = new ulong[1 << InfoBits];

        FunctionInfo Info(ulong function, Func<ulong, FunctionInfo> lookup, bool count)
        {
            int i = (int)((function * 0x9E3779B97F4A7C15UL) >> (64 - InfoBits));
            var info = _infos[i];
            if (info == null || _infoKeys[i] != function)
            {
                if (info != null)
                    FlushInfo(i);
                _infoKeys[i] = function;
                _infos[i] = info = lookup(function);
            }
            if (count)
                _infoEvents[i]++;
            return info;
        }

        void FlushInfo(int i)
        {
            if (_infoEvents[i] == 0)
                return;
            ulong function = _infoKeys[i];
            _eventCounts[function] = (_eventCounts.TryGetValue(function, out ulong n) ? n : 0) + _infoEvents[i];
            _infoEvents[i] = 0;
        }

        void FlushInfos()
        {
            for (int i = 0; i < _infos.Length; i++)
                if (_infos[i] != null)
                {
                    FlushInfo(i);
                    _infos[i] = null;
                }
        }
        public IReadOnlyList<(string Function, ulong Events)> TopRecorded(Func<ulong, FunctionInfo> function) =>
            _eventCounts.OrderByDescending(kv => kv.Value).Take(8).Select(kv => (function(kv.Key).Display, kv.Value)).ToList();
        public IReadOnlyList<(string Function, bool Library, bool Os, ulong Events)> TopEvents(Func<ulong, FunctionInfo> function) =>
            _eventCounts.OrderByDescending(kv => kv.Value).Take(8)
                .Select(kv => (function(kv.Key).Display, function(kv.Key).IsLibrary, function(kv.Key).Os != OsKind.None, kv.Value)).ToList();
        readonly Dictionary<string, ulong> _lostByKind = new Dictionary<string, ulong>(StringComparer.Ordinal);
        public IReadOnlyDictionary<string, ulong> LostByKind => _lostByKind;

        /// <summary>The depth of the deepest wait seen so far (0: none yet). The reader records a few levels below it.</summary>
        public int MaxWaitDepth { get; private set; }

        public DateTime TimeOf(ulong tsc) =>
            DateTime.FromFileTimeUtc((long)(_startFiletime + (tsc > _startTsc ? (tsc - _startTsc) / _tscPerSecond * 1e7 : 0))).ToLocalTime();

        double Ms(ulong ticks) => ticks / _tscPerSecond * 1e3;

        /// <summary>
        /// A new thread has the slot: its stack, its own tree and its wait state were the old
        /// thread's. The merged trees keep what the old thread did.
        /// </summary>
        public void ForgetSlot(int slot) => _renewedSlots.Add(slot); // done by Process (see there)

        // Slots another thread took since the last Process. Their old thread's state goes when the
        // new thread's first events come (or after this Process, if none came): forgotten at once,
        // the old thread's last events (read in this batch) had no kind left and were left out.
        readonly HashSet<int> _renewedSlots = new HashSet<int>();
        // Per slot: the generation (the runtime counts the threads that had a slot) whose thread's
        // state and kind (_kindOfSlot) the story has.
        readonly Dictionary<int, uint> _generationOfSlot = new Dictionary<int, uint>();
        // Per slot and generation: the kind the snapshots gave its thread; per slot: its generation now.
        readonly Dictionary<(int Slot, uint Generation), string> _kindOfGeneration = new Dictionary<(int, uint), string>();
        readonly Dictionary<int, uint> _currentGeneration = new Dictionary<int, uint>();
        readonly HashSet<int> _unavailableSlots = new HashSet<int>();
        /// <summary>Whether the story's state of a slot is its current thread's (its events since it came were read).</summary>
        bool HasCurrentThread(int slot)
        {
            if (_unavailableSlots.Contains(slot) || !_treeSlots.ContainsKey(slot))
                return false; // no current identity, or no events from this thread yet
            _currentGeneration.TryGetValue(slot, out uint now);
            _generationOfSlot.TryGetValue(slot, out uint had);
            return had != SharedBlock.UnknownGeneration && had == now; // 0 == 0 supports legacy runtimes
        }

        // Per slot: its thread's kind in the last update (it can get another name while it runs: KindRenames).
        readonly Dictionary<int, string> _kindOfSlot = new Dictionary<int, string>();

        /// <summary>Whether a kind is known for the slot (from an earlier update).</summary>
        public bool KnowsSlot(int slot) => _kindOfSlot.ContainsKey(slot);

        /// <param name="endedKinds">Kinds of slots whose thread ended before an update saw it (from their pair tables).</param>
        /// <param name="generations">Per slot: its generation now (the snapshot's).</param>
        /// <param name="completeTo">All threads' events before this time are in this batch or an earlier one: the waits that ended
        /// before it get their wakers (Wakes.cs). 0: not known. MaxValue: there are no more events.</param>
        /// <param name="allReadTo">The same without leaving out a ring that can't be read (SharedBlock.AllReadTo). 0: as completeTo.</param>
        public void Process(IReadOnlyList<SlotEvents> batch, Dictionary<int, string> slotKinds, Func<ulong, FunctionInfo> function,
            IReadOnlyDictionary<int, string>? endedKinds = null, IReadOnlyDictionary<int, uint>? generations = null,
            IReadOnlyCollection<int>? unavailableSlots = null, ulong completeTo = 0, ulong allReadTo = 0)
        {
            _lastSlotKinds = slotKinds;
            generations ??= new Dictionary<int, uint>();
            _unavailableSlots.Clear();
            if (unavailableSlots != null)
                _unavailableSlots.UnionWith(unavailableSlots);
            // Whose events they are: by the generation the batch was read with (SharedBlock: at the
            // read position, advanced at each marker; UnknownGeneration: left out). Each generation
            // keeps the kind the snapshots gave it (the slot's kind now is the current one's): an
            // older thread's events read later still find theirs. The story moves a slot to another
            // thread only where its events do (a marker, or a batch of another generation), never by
            // the snapshot alone: it gave the old thread's later events no kind and no stack.
            foreach (var kv in slotKinds)
                if (generations.TryGetValue(kv.Key, out uint g))
                    _kindOfGeneration[(kv.Key, g)] = kv.Value;
            if (endedKinds != null)
                foreach (var kv in endedKinds)
                    if (generations.TryGetValue(kv.Key, out uint g) && !_kindOfGeneration.ContainsKey((kv.Key, g)))
                        _kindOfGeneration[(kv.Key, g)] = kv.Value;
            foreach (var kv in generations)
                _currentGeneration[kv.Key] = kv.Value;
            foreach (var slot in batch)
                if (slot.ThreadId != 0 && slot.ThreadGeneration != SharedBlock.UnknownGeneration)
                    _threadOfGeneration[(slot.Slot, slot.ThreadGeneration)] = slot.ThreadId;
            // A thread no snapshot had (it came and went between two analyses, its slot taken by the next thread before
            // its pairs were read): its kind from the pairs of its own events, named as the analysis names a thread
            // (FlowAnalysis.KindOf). Its events were left out ("thread kind not known").
            string? KindFromEvents(SlotEvents slot, int from, uint generation)
            {
                if (generation == SharedBlock.UnknownGeneration || generation == 0 || OnlyStarts(slot.Slot, generation))
                    return null;
                var guess = new KindGuess();
                for (int i = from; i < slot.Events.Length && !slot.Events[i].IsNewThread; i++)
                    guess.Add(slot.Events[i]);
                return Named(slot.Slot, slot.ThreadId, generation, guess);
            }
            bool OnlyStarts(int slot, uint generation) => StartupSlots.Contains(slot) && _currentGeneration.TryGetValue(slot, out uint now) && now == generation;
            string? Named(int slot, uint threadId, uint generation, KindGuess guess)
            {
                if (OnlyStarts(slot, generation))
                    return null;
                string? kind = guess.Kind(slot, threadId, function);
                if (kind != null)
                {
                    _kindOfGeneration[(slot, generation)] = kind;
                    Perf.Count("story: kind from the events", 1);
                }
                return kind;
            }
            string? KindOf(int slot, uint generation)
            {
                if (generation == SharedBlock.UnknownGeneration)
                    return null;
                if (generation == 0) // not known (a runtime without generations): the slot's kind now
                    return slotKinds.TryGetValue(slot, out var now) ? now : _kindOfSlot.TryGetValue(slot, out var last) ? last : null;
                return _kindOfGeneration.TryGetValue((slot, generation), out var kind) ? kind : null;
            }
            // The story's state of a slot goes to another thread: its stack, own tree and wait state go
            // (not ForgetTreeStack: for a gap, the old frames would be taken for the new thread's and
            // its calls not counted); the older generations' kinds are no longer needed.
            SlotState Switch(int slot, uint generation, SlotState state)
            {
                if (generation == 0)
                    return state;
                if (_generationOfSlot.TryGetValue(slot, out uint had) && had != generation)
                {
                    // The one before it: held events of it get no kind any more. Settled in the next update only, they held up
                    // the others' wakes until then.
                    if (generation != SharedBlock.UnknownGeneration && _undecided.TryGetValue((slot, had), out var held))
                        LeaveOut(slot, had, held.Events, held.Gaps, false);
                    _startupOpen.Remove((slot, had));
                    ForgetTreeSlot(slot);
                    SignalNotSeenReturning(slot);
                    ForgetReads(slot);
                    _slots[slot] = state = new SlotState();
                    if (generation != SharedBlock.UnknownGeneration)
                    {
                        foreach (var key in _kindOfGeneration.Keys.Where(k => k.Slot == slot && k.Generation < generation).ToList())
                            _kindOfGeneration.Remove(key);
                        foreach (var key in _threadOfGeneration.Keys.Where(k => k.Slot == slot && k.Generation < generation).ToList())
                            _threadOfGeneration.Remove(key);
                    }
                }
                _generationOfSlot[slot] = generation;
                return state;
            }

            void LeaveOut(int slot, uint generation, List<RawEvent> events, List<int> gaps, bool over)
            {
                GiveUp(events, gaps, null, over ? null : (slot, generation));
                NoteSignalsOf(slot, generation, events, gaps, function, over);
                _undecided.Remove((slot, generation));
                _heldWakes.Remove((slot, generation));
                _undecidedCount -= events.Count;
            }

            // Renamed kinds: only of slots whose thread the story has now (another thread's is no rename).
            var renewed = new HashSet<int>(slotKinds.Keys.Where(k => generations.TryGetValue(k, out uint g) && _generationOfSlot.TryGetValue(k, out uint had) && had != g));
            RenamedKinds(slotKinds, renewed, generations, function);
            // Events held for a kind not known yet: first, now that it is known (still the slot's thread in the story:
            // else its stack, the newer thread's, would go). Not known after 20 updates, or the slot's next thread came
            // meanwhile: left out.
            _lastFunction = function;
            batch = ContinueStartup(batch, function);
            // The threads of this update without a kind yet: named from their held events and all of the update's reads
            // of them together (a gap, or a first read of only start-up code, kept the kind from the reads before the one
            // that had it: held events came after the thread's newer calls).
            {
                Dictionary<(int Slot, uint Generation), (KindGuess Guess, uint ThreadId)>? unnamed = null;
                foreach (var read in batch)
                {
                    uint g = read.Generation;
                    bool named = g == SharedBlock.UnknownGeneration || g == 0 || KindOf(read.Slot, g) != null; // once per thread
                    KindGuess? guess = null;
                    KindGuess GuessOf(int slot, uint generation, uint threadId)
                    {
                        unnamed ??= new Dictionary<(int, uint), (KindGuess, uint)>();
                        if (!unnamed.TryGetValue((slot, generation), out var known))
                        {
                            known = (new KindGuess(), threadId);
                            if (_undecided.TryGetValue((slot, generation), out var held))
                                known.Guess.AddAll(held.Events, held.Gaps);
                            unnamed[(slot, generation)] = known;
                        }
                        return known.Guess;
                    }
                    // A read after lost events: its gap separates what came before from what comes after, also when it has
                    // no events of its own (it was noted with a read's first event only).
                    if (read.Lost > 0 && !named)
                    {
                        guess = GuessOf(read.Slot, g, read.ThreadId);
                        guess.Gap();
                    }
                    foreach (var e in read.Events)
                    {
                        if (e.IsNewThread)
                        {
                            g = (uint)e.Object;
                            named = g == SharedBlock.UnknownGeneration || g == 0 || KindOf(read.Slot, g) != null;
                            guess = null; // a new thread: its own calls from here
                            continue;
                        }
                        if (named)
                            continue;
                        guess ??= GuessOf(read.Slot, g, read.ThreadId);
                        guess.Add(e);
                    }
                }
                if (unnamed != null)
                    foreach (var kv in unnamed)
                        Named(kv.Key.Slot, kv.Value.ThreadId, kv.Key.Generation, kv.Value.Guess);
            }
            // Its kind also from this batch's events of the thread (before, they were processed and the held ones only
            // next time, after them: the thread's newer calls lost their frames).
            IEnumerable<SlotEvents> slots = batch;
            if (_undecided.Count > 0)
            {
                var decided = new List<SlotEvents>();
                foreach (var kv in _undecided.ToList())
                {
                    var (at, generation) = kv.Key;
                    bool still = !_generationOfSlot.TryGetValue(at, out uint had) || had == generation;
                    // Named by the pass above (its held events with all of the update's reads of it), if at all.
                    if (still && KindOf(at, generation) != null)
                        decided.AddRange(Pieces(at, generation, kv.Value.Events, kv.Value.Gaps, kv.Value.ThreadId));
                    else if (still && kv.Value.Updates < 20)
                    {
                        _undecided[kv.Key] = (kv.Value.Events, kv.Value.Gaps, kv.Value.ThreadId, kv.Value.Updates + 1);
                        continue;
                    }
                    else
                    {
                        LeaveOut(at, generation, kv.Value.Events, kv.Value.Gaps, !still);
                        continue;
                    }
                    _undecided.Remove(kv.Key);
                    _heldWakes.Remove(kv.Key);
                    _undecidedCount -= kv.Value.Events.Count;
                }
                slots = decided.Concat(ContinueStartup(batch, function)); // of the threads given up just now
            }
            foreach (var slot in slots)
            {
                if (!_slots.TryGetValue(slot.Slot, out var state))
                    _slots[slot.Slot] = state = new SlotState();
                uint owner = slot.Generation;
                state = Switch(slot.Slot, owner, state);
                if (slot.Lost > 0)
                {
                    // A gap: the calls in progress are unknown now.
                    LostEvents += slot.Lost;
                    string lostKind = KindOf(slot.Slot, owner) ?? "(not known yet)";
                    _lostByKind[lostKind] = (_lostByKind.TryGetValue(lostKind, out ulong lost) ? lost : 0) + slot.Lost;
                }
                if (slot.Lost > 0 || slot.GapBefore)
                {
                    ForgetTreeStack(slot.Slot);
                    HistoryGap(slot.Slot);
                    SignalNotSeenReturning(slot.Slot);
                    ForgetMutexesOf(slot.Slot);
                }
                string? kind = KindOf(slot.Slot, owner) ?? KindFromEvents(slot, 0, owner);
                string? touched = null; // the kind whose tree this slot's events change (its page tree is built again)
                // Noted once per thread (its kind and generation change only at a new thread's marker): per event, a
                // hash set and a dictionary took 1.5 s of 12 for MariaDB's 20 million events.
                bool noted = false;
                History? history = null;
                TreeSlot? treeSlot = null; // its tree state (stack), looked up once per thread (Switch may forget it)
                int index = -1;
                // Lost events before this read: the thread's held events end there (a gap), also with no event of its own.
                if (slot.Lost > 0)
                    GapInHeld(slot.Slot, owner);
                if (slot.Events.Length > 0)
                    _newestEvent = Math.Max(_newestEvent, slot.Events[slot.Events.Length - 1].Tsc);
                foreach (var e in slot.Events)
                {
                    index++;
                    if (e.IsNewThread)
                    {
                        owner = (uint)e.Object;
                        state = Switch(slot.Slot, owner, state);
                        kind = KindOf(slot.Slot, owner) ?? KindFromEvents(slot, index + 1, owner);
                        noted = false;
                        treeSlot = null;
                        continue;
                    }
                    if (kind == null)
                    {
                        // A thread whose kind is not known yet (only its start-up code so far: a thread_local's
                        // initializer): held for the next update, when its kind is known (burst left 2 out).
                        if (owner != SharedBlock.UnknownGeneration && owner != 0 && _undecidedCount < MaxUndecided)
                        {
                            if (!_undecided.TryGetValue((slot.Slot, owner), out var held))
                                _undecided[(slot.Slot, owner)] = held = (new List<RawEvent>(), new List<int>(), slot.ThreadId, 0);
                            held.Events.Add(e);
                            HoldWakes(slot.Slot, owner, e, Info(e.Function, function, false));
                            _undecidedCount++;
                            continue;
                        }
                        if (OnlyStarts(slot.Slot, owner))
                            StartupOnlyEvents++; // no room to hold more of it
                        else
                            UnknownKindEvents++;
                        GapInHeld(slot.Slot, owner);
                        NoteSignal(slot.Slot, owner, e, Info(e.Function, function, false)); // it can have ended a wait all the same
                        Perf.Count(owner == SharedBlock.UnknownGeneration ? "story: left out: generation not known"
                            : owner == 0 ? "story: left out: no generation (old runtime)" : "story: left out: no kind for the generation", 1);
                        continue;
                    }
                    if (!ReferenceEquals(kind, touched))
                    {
                        Touch(kind);
                        touched = kind;
                    }
                    long b0 = Perf.DetailNow;
                    if (!noted)
                    {
                        NoteContributor(kind, slot.Slot, owner);
                        history = HistoryOf(slot.Slot, owner);
                        noted = true;
                    }
                    if (!history!.Full)
                        Remember(history, e);
                    var info = Info(e.Function, function, true);
                    long c0 = Perf.DetailNow;
                    _evTicks[12] += c0 - b0;
                    ClassifyWait(state, slot.Slot, kind, e, info, function);
                    _evTicks[0] += Perf.DetailNow - c0;
                    long t0 = Perf.DetailNow;
                    // Most events are own calls: they signal nothing, and end a signal's call only while one is open.
                    var signal = info.Os != OsKind.None || e.IsExit && _openSignals.Count > 0 ? NoteSignal(slot.Slot, owner, e, info) : null;
                    TreeEvent(slot.Slot, owner, kind, e, info, function, signal, ref treeSlot);
                    _evTicks[e.IsExit ? 2 : 1] += Perf.DetailNow - t0;
                }
            }
            _renewedSlots.Clear();
            long w0 = Perf.DetailNow;
            DecideWakes(completeTo, allReadTo);
            _evTicks[11] += Perf.DetailNow - w0;
            TrimApcs();
            FlushInfos();
            ForgetKept();
            FlushEventTimers();
        }

        // Waits for an answer to the thread's own request: the own function that waits was called after
        // the last wait and wrote, connected or signalled before waiting (push a job, then wait on its
        // event; send, then recv), or the thread last wrote to the handle it now waits on (sendLine,
        // then readLine on the same socket). The others wait for work (pop, accept, select,
        // GetMessage), also when the loop answered someone before (select after send). Counted per
        // thread kind and OS wait function; FlowAnalysis looks for a thread's wait for work among them,
        // and the call tree puts a loop's wait for work first.
        readonly Dictionary<(string Kind, ulong Wait), (int Answers, int Total)> _waitAnswers =
            new Dictionary<(string Kind, ulong Wait), (int Answers, int Total)>();
        public IReadOnlyDictionary<(string Kind, ulong Wait), (int Answers, int Total)> WaitAnswers => _waitAnswers;

        void ClassifyWait(SlotState state, int slot, string kind, RawEvent e, FunctionInfo info, Func<ulong, FunctionInfo> function)
        {
            var os = info.Os;
            if (os == OsKind.None)
                return;
            if (e.IsExit)
            {
                if (OsKinds.IsWait(os))
                    state.LastWaitEnd = e.Tsc;
                return;
            }
            // Releasing a mutex hands it on: no request whose answer a wait after it waits for.
            if (os == OsKind.Signal && info.Method == "ReleaseMutex")
                return;
            if (OsKinds.IsOutput(os) || os == OsKind.Signal)
            {
                state.LastAsk = e.Tsc;
                state.LastAskObject = e.Object;
                return;
            }
            if (os == OsKind.Lock)
                state.WaitIsAnswer = false; // waits for the lock's owner (named by the lock table), not for an answer
            if (os == OsKind.Sleep || os == OsKind.Lock || !OsKinds.IsWait(os))
                return;
            // A loop, not a lambda: one that captured the event made a closure object for every OS call.
            TreeFrame? owner = null;
            var frames = TreeStack(slot);
            for (int i = frames.Count - 1; i >= 0 && owner == null; i--)
            {
                var f = frames[i];
                if (f.Depth < e.Depth && f.Start != 0 && function(f.Node.Function) is { IsLibrary: false, Os: OsKind.None })
                    owner = f;
            }
            bool answer = owner != null && owner.Start > state.LastWaitEnd && state.LastAsk > owner.Start ||
                state.LastAsk > state.LastWaitEnd && e.Object != 0 && e.Object == state.LastAskObject;
            _waitAnswers.TryGetValue((kind, e.Function), out var n);
            n = (n.Answers + (answer ? 1 : 0), n.Total + 1);
            // Not from one time alone: a thread that signals its starter it runs, then waits for work, signals and
            // waits once (MariaDB's slave_deadlock_handler, red as stuck while idle). A request is one the thread asked again.
            int asked = 0;
            if (answer)
                state.AskedAndWaited[e.Function] = asked = (state.AskedAndWaited.TryGetValue(e.Function, out int before) ? before : 0) + 1;
            state.WaitIsAnswer = answer && asked >= 2;
            if (n.Total > 2000)
                n = (n.Answers / 2, n.Total / 2); // recent behaviour counts more
            _waitAnswers[(kind, e.Function)] = n;
        }

        // The kind of a slot as last seen.
        string? SlotKind(int slot) => _lastSlotKinds != null && _lastSlotKinds.TryGetValue(slot, out var k) ? k : null;
        Dictionary<int, string>? _lastSlotKinds;

        // The thread of a window (0: not a window, or gone). Windows of another process can be asked.
        readonly Dictionary<ulong, uint> _windowThreads = new Dictionary<ulong, uint>();
        uint WindowThread(ulong window)
        {
            if (window == 0)
                return 0; // PostMessage(NULL): the poster's own queue
            if (!_windowThreads.TryGetValue(window, out uint thread))
                _windowThreads[window] = thread = GetWindowThreadProcessId(new IntPtr((long)window), IntPtr.Zero);
            return thread;
        }
        [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr processId);

        // Names of the handles of OS calls (files, sockets).
        IReadOnlyDictionary<ulong, OsHandle> _handles = new Dictionary<ulong, OsHandle>();
        Dictionary<ulong, ulong> _socketPairs = new Dictionary<ulong, ulong>();
        public void SetHandles(IReadOnlyDictionary<ulong, OsHandle>? handles)
        {
            _handles = handles ?? new Dictionary<ulong, OsHandle>();
            _socketPairs = LoopbackPairs.Of(_handles.Values);
        }

        // A write on a socket whose peer is in this process (a loopback pair): it wakes the thread waiting
        // on the peer, like a signal on that object. The peer's handle; 0: not such a write.
        ulong PairedWrite(FunctionInfo info, ulong socket) =>
            info.Os == OsKind.Write && socket != 0 && _socketPairs.TryGetValue(socket, out ulong peer) ? peer : 0;

        string? EndpointOf(ulong handle) => _handles.TryGetValue(handle, out var h) ? h.Endpoint : null;
        // The endpoint of a call made at tsc: not when the handle's value was named for another file or
        // socket after it (closed, the value came back).
        string? EndpointAt(ulong handle, ulong tsc) => HandleOfAt(handle, tsc)?.Endpoint;
        // The handle as it was named at tsc (ulong.MaxValue: the latest name).
        OsHandle? HandleOfAt(ulong handle, ulong tsc)
        {
            // The name it had then (the naming log); else the table's latest, if named before the call.
            if (HandleAt?.Invoke(handle, tsc) is var (known, at) && known)
                return at;
            return _handles.TryGetValue(handle, out var h) && (h.Since == 0 || h.Since <= tsc) ? h : null;
        }
        /// <summary>The name a handle had at a time, from the runtime's naming log (OsBlock.HandleAt).</summary>
        public Func<ulong, ulong, (bool Known, OsHandle? Handle)>? HandleAt { get; set; }
    }
}
