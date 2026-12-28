// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    public sealed class ModelSnapshot
    {
        public ModelSnapshot(double totalRate, uint slotsUsed, uint activeThreads, ulong dropped, bool processExited,
            IReadOnlyList<FlowView> flows, StoryView? story = null)
        {
            Story = story ?? StoryView.Off;
            Flows = flows;
            TotalRate = totalRate;
            SlotsUsed = slotsUsed;
            ActiveThreads = activeThreads;
            Dropped = dropped;
            ProcessExited = processExited;
        }

        public double TotalRate { get; }  // all hooked calls/s, including library calls
        public uint SlotsUsed { get; }
        public uint ActiveThreads { get; }
        public uint OverflowThreads { get; internal set; } // threads that got no slot: the runtime's slots were all taken when they started
        /// <summary>The process's threads without recorded calls, by start function (QuietThreads.Describe).</summary>
        public IReadOnlyList<string> QuietThreads { get; internal set; } = Array.Empty<string>();
        public ulong Dropped { get; }
        public bool ProcessExited { get; }

        /// <summary>One flow per thread kind: where it waits for work, how often (for the dump).</summary>
        public IReadOnlyList<FlowView> Flows { get; }

        /// <summary>The call trees and the links between threads while event recording is on.</summary>
        public StoryView Story { get; }

        /// <summary>When the events it shows were read (FILETIME UTC; 0: not known): how old a page is when shown.</summary>
        public long StateAt { get; internal set; }
        /// <summary>When the update was done (FILETIME UTC).</summary>
        public long MadeAt { get; internal set; }
        /// <summary>When it was handed to the window (FILETIME UTC; after the recording and the muting): how long it waited for it.</summary>
        public long HandedAt { get; internal set; }
        /// <summary>The threads in boxes of their own it was built with (the list LiveSession.SplitThreads was set to).</summary>
        public IReadOnlyCollection<uint> SplitThreads { get; internal set; } = Array.Empty<uint>();
    }

    /// <summary>
    /// Turns the runtime's function pairs and call events into the snapshot the views show: the
    /// thread kinds (FlowAnalysis), the call trees and links (StoryBuilder), the call rate.
    /// </summary>
    public sealed class LiveModel
    {
        readonly double _tscPerSecond;
        readonly Dictionary<ulong, FunctionInfo> _functions = new Dictionary<ulong, FunctionInfo>();
        // A function's address the first time it was seen, by its address now: a dll unloaded and loaded
        // again (LoadLibrary) may come at another address; its functions are the same ones (by module
        // and offset), so the call trees, places and counts go on under the first address.
        readonly Dictionary<ulong, ulong> _canonical = new Dictionary<ulong, ulong>();
        readonly Dictionary<string, ulong> _firstAddress = new Dictionary<string, ulong>(StringComparer.Ordinal);

        ulong Canonical(ulong address, ISymbols symbols)
        {
            if (address == 0)
                return 0;
            if (_canonical.TryGetValue(address, out ulong known))
                return known;
            ulong first = address;
            if (Os == null || !Os.Apis.ContainsKey(address))
            {
                var symbol = symbols.Resolve(address);
                if (symbol.Resolved)
                {
                    // Its module and its place in it: a DLL loaded again at another address has its
                    // functions at the same offsets. Not the name: overloads (Read(Inputs),
                    // Read(Outputs)) and static functions of different files share one.
                    // And its build: a DLL rebuilt and loaded again (a plugin while it is developed) has
                    // other functions at the old offsets; they took the old ones' identities and names.
                    string key = symbol.Module + "@" + symbol.ModuleStamp.ToString("X", System.Globalization.CultureInfo.InvariantCulture) +
                        "!" + symbol.Offset.ToString("X", System.Globalization.CultureInfo.InvariantCulture);
                    if (!_firstAddress.TryGetValue(key, out first))
                    {
                        // Another DLL's function now where an unloaded one was (its address is that
                        // one's identity in the trees): an identity of its own, resolved at its address.
                        first = _ids.Contains(address) ? NewId(address) : address;
                        _firstAddress[key] = first;
                    }
                }
                else if (_former.TryGetValue(address, out ulong former))
                    first = former; // an unloaded DLL's function (still in the pair tables): what it was
            }
            _ids.Add(first);
            if (!_addressesOf.TryGetValue(first, out var addresses))
                _addressesOf[first] = addresses = new List<ulong>();
            addresses.Add(address);
            if (_functions.TryGetValue(first, out var again))
                again.Unloaded = false;
            return _canonical[address] = first;
        }

        // Identities in use (a function's first address, or a made-up one), the addresses each has
        // now (where the runtime mutes it), and where a made-up one is resolved.
        readonly HashSet<ulong> _ids = new HashSet<ulong>();
        readonly Dictionary<ulong, List<ulong>> _addressesOf = new Dictionary<ulong, List<ulong>>();
        readonly Dictionary<ulong, ulong> _resolveAt = new Dictionary<ulong, ulong>();
        readonly Dictionary<ulong, ulong> _former = new Dictionary<ulong, ulong>(); // address -> identity, of unloaded modules
        ulong _nextId = 0xFFFF_0000_0000_0000;
        ulong NewId(ulong address)
        {
            ulong id = ++_nextId; // above any user-mode address
            _resolveAt[id] = address;
            return id;
        }
        ulong RealAddress(ulong id) => _resolveAt.TryGetValue(id, out ulong address) ? address : id;

        // Where a thread was started: its functions as they were when the start was first seen. Looked up again after a DLL was
        // replaced by another build at the same address, a start before that was said to be in the new build's function.
        // (A thread id used again: another start, with frames of its own.)
        ulong[] StartPlace(uint thread, ulong[] frames, ISymbols symbols)
        {
            if (!_startPlaces.TryGetValue(thread, out var place) || !ReferenceEquals(place.Frames, frames))
                _startPlaces[thread] = place = (frames, frames.Select(f => Canonical(f, symbols)).ToArray());
            return place.Functions;
        }
        readonly Dictionary<uint, (ulong[] Frames, ulong[] Functions)> _startPlaces = new Dictionary<uint, (ulong[], ulong[])>();

        // Modules unloaded or replaced since the last update (SymbolResolver): the addresses in them
        // are found again (another DLL may be there now; its functions are not the old ones).
        void ForgetModules(IReadOnlyList<(ulong Base, ulong End)> ranges)
        {
            bool In(ulong a) => ranges.Any(r => a >= r.Base && a < r.End);
            foreach (ulong address in _canonical.Keys.Where(In).ToList())
            {
                ulong id = _canonical[address];
                _canonical.Remove(address);
                _former[address] = id;
                if (_addressesOf.TryGetValue(id, out var addresses))
                    addresses.Remove(address);
                if (_functions.TryGetValue(id, out var gone) && !(_addressesOf.TryGetValue(id, out var left) && left.Count > 0))
                    gone.Unloaded = true;
            }
        }

        /// <summary>The runtime's addresses of functions (identities as in HotFunctions): where it mutes them now.</summary>
        public IReadOnlyCollection<ulong> AddressesNow(IEnumerable<ulong> functions) =>
            functions.SelectMany(f => _addressesOf.TryGetValue(f, out var a) && a.Count > 0 ? (IEnumerable<ulong>)a : new[] { RealAddress(f) }).Distinct().ToList();

        // Muted in the runtime: at one of its addresses now (a DLL loaded again elsewhere: at the new one).
        bool IsMutedNow(ulong function) =>
            Os != null && (Os.IsMuted(function) || _addressesOf.TryGetValue(function, out var a) && a.Any(Os.IsMuted));
        readonly Dictionary<(int Slot, ulong Caller, ulong Callee), ulong> _previous = new Dictionary<(int, ulong, ulong), ulong>();
        readonly Dictionary<int, uint> _generations = new Dictionary<int, uint>(); // per slot: the thread it had when last seen
        readonly FlowAnalysis _flows = new FlowAnalysis();
        double _previousTime = double.NaN;
        double _totalRate;
        ulong _retiredDelta; // calls of threads that ended since the last update not counted yet (Retire): in this update's rate

        readonly StoryBuilder _story;

        /// <summary>The deepest wait call seen in the story (0: none yet).</summary>
        public int StoryWaitDepth => _story.MaxWaitDepth; // the deepest wait the call trees saw
        /// <summary>Events held for their thread's kind (StoryBuilder.HeldEvents).</summary>
        public int HeldEvents => _story.HeldEvents;
        /// <summary>... of a thread that came lately (StoryBuilder.HeldLately).</summary>
        public bool HeldLately => _story.HeldLately;
        /// <summary>At the end: the events still held for a kind are counted (StoryBuilder.FinishHeld).</summary>
        public void FinishHeld() => _story.FinishHeld();

        /// <summary>False while a replay feeds part of an update: muted calls are not shared out then (StoryBuilder.SharesMutedCalls).</summary>
        public bool SharesMutedCalls { get => _story.SharesMutedCalls; set => _story.SharesMutedCalls = value; }
        /// <summary>The depth calls are recorded to (deeper calls are not in the story's call trees).</summary>
        public int RecordDepth { get => _story.RecordDepth; set => _story.RecordDepth = value; }
        public int MinRecordDepth { get => _story.MinRecordDepth; set => _story.MinRecordDepth = value; }
        /// <summary>The recording depth from this moment (tsc) on.</summary>
        public void NoteRecordDepth(ulong tsc, int depth) => _story.NoteRecordDepth(tsc, depth);

        /// <summary>Threads (ids) whose own call tree the snapshots include.</summary>
        public IReadOnlyCollection<uint> DetailThreads { get => _story.DetailThreads; set => _story.DetailThreads = value; }
        public IReadOnlyCollection<string>? ShownKinds { get => _story.ShownKinds; set => _story.ShownKinds = value; }
        /// <summary>Threads shown in a box of their own (StoryBuilder.SplitThreads).</summary>
        public IReadOnlyCollection<uint> SplitThreads { get => _story.SplitThreads; set => _story.SplitThreads = value; }

        /// <summary>The deepest wait call estimated from the call graph, before recording (0: unknown).</summary>
        public int EstimatedWaitDepth => _flows.MaxWaitDepth;

        readonly HashSet<ulong> _muted = new HashSet<ulong>(); // every function muted so far (the runtime keeps them muted)

        /// <summary>Functions called so often that the runtime should not record their events.</summary>
        public IReadOnlyCollection<ulong> HotFunctions => _lossMuted.Count == 0 ? _flows.HotFunctions : _flows.HotFunctions.Concat(_lossMuted).ToList();

        // Each hot function is muted on its own rate (HotCallsPerSecond); hundreds of less called ones
        // (a header-only library's std::function, string, iterator helpers in Debug: cpp-httplib lost
        // 300,000 events a second) still overflow the rings. While events are lost in two updates in a
        // row (not the start's one-time backlog): also the functions that write the most events now, as
        // many as make up the lost events; at most a quarter of the runtime's table.
        readonly HashSet<ulong> _lossMuted = new HashSet<ulong>();
        ulong _lostBefore;
        bool _lostLastTime;

        void MuteForLosses(IReadOnlyList<SlotEvents> events)
        {
            ulong lost = _story!.LostEvents - _lostBefore;
            _lostBefore = _story.LostEvents;
            bool again = _lostLastTime;
            _lostLastTime = lost > 0;
            if (lost == 0 || !again)
                return;
            // Who writes the events now: this update's kept events per function, scaled up by the lost ones (a
            // sample of the same time: the drainer keeps each slot's oldest of every read, all through the update).
            // Not the analysis's call rates: under load it runs every few updates, over a time mostly before the
            // burst; all 2,999 candidates together did not make up the lost calls, and every one of them was muted
            // (MariaDB, 8 clients), thousands of small helpers, the page full of "(muted)" rows.
            var counts = new Dictionary<ulong, long>();
            long kept = 0;
            foreach (var slot in events)
                foreach (var e in slot.Events)
                    if (!e.IsNewThread)
                    {
                        counts[e.Function] = (counts.TryGetValue(e.Function, out long n) ? n : 0) + 1;
                        kept++;
                    }
            if (kept == 0)
                return;
            double scale = (kept + (double)lost) / kept, left = lost;
            // Functions muted now that wrote events in this update stop writing them: the hot ones found in this
            // update (muted after it), and those muted since its events were written (the last round's: else the
            // next update's losses, still with their events, muted 923 more).
            foreach (var kv in counts)
                if (_muted.Contains(kv.Key) || _lossMuted.Contains(kv.Key) || IsMutedNow(kv.Key))
                    left -= kv.Value * scale;
            // Not where threads wait, nor functions that make OS calls (the analysis's candidates); signals too.
            var allowed = new HashSet<ulong>(_flows.MuteCandidates.Select(c => c.Function));
            int room = (Os?.MutedMax ?? 512) / 4, before = _lossMuted.Count; // the rest of the runtime's table for the hot functions
            foreach (var kv in counts.OrderByDescending(kv => kv.Value))
            {
                if (left <= 0 || _lossMuted.Count >= room)
                    break;
                if (!allowed.Contains(kv.Key) && Os?.IsSignal(kv.Key) != true || _muted.Contains(kv.Key) || IsMutedNow(kv.Key) || !_lossMuted.Add(kv.Key))
                    continue;
                left -= kv.Value * scale;
            }
            Perf.Count("mute for losses: functions", _lossMuted.Count - before);
        }

        /// <summary>A slot's pairs also after its thread ended (SharedBlock.ReadSlotEdges); null: not known.</summary>
        public Func<int, List<SlotEdge>>? EndedSlotEdges { get; set; }
        /// <summary>An ended thread's final pairs and its slot's generation (SharedBlock.ReadEndedSlot).</summary>
        public Func<int, (List<SlotEdge> Edges, uint Generation)?>? EndedSlot { get; set; }
        // Threads whose last pairs are counted (each once). Per slot the last RetiredKept generations, and below them all: every
        // thread ever was kept (5,001 for one slot's threads). A slot's threads end in their order;
        // their finals can come in another (the drainer's, the snapshot's), but not 16 threads apart.
        readonly Dictionary<int, (uint Below, List<uint> Kept)> _retired = new Dictionary<int, (uint, List<uint>)>();
        internal const int RetiredKept = 16;
        internal ulong RetiredCalls { get; private set; } // the last calls of ended threads counted (for the checks)
        internal int RetiredEntries => _retired.Values.Sum(r => r.Kept.Count);
        bool NewlyRetired(int slot, uint generation)
        {
            if (!_retired.TryGetValue(slot, out var r))
                _retired[slot] = r = (0, new List<uint>());
            if (generation <= r.Below || r.Kept.Contains(generation))
                return false;
            r.Kept.Add(generation);
            if (r.Kept.Count > RetiredKept)
            {
                uint oldest = r.Kept.Min();
                r.Kept.Remove(oldest);
                _retired[slot] = (Math.Max(r.Below, oldest), r.Kept);
            }
            return true;
        }
        /// <summary>Ended threads' final pairs the drainer took (SharedBlock.TakeFinals); null: none (a replay).</summary>
        public Func<Func<int, uint, bool>, List<(int Slot, uint Generation, List<SlotEdge> Edges)>>? TakeEndedFinals { get; set; }

        // The final pairs the drainer took of threads whose end this update's snapshot shows (ended, or another thread in the
        // slot already): before a slot another thread took is forgotten (that kept the counts of the last analysis instead).
        // Not of a thread this snapshot still shows running (read before its end): its analysis would count it again.
        void RetireTaken(BlockSnapshot snapshot, ISymbols symbols, Func<ulong, FunctionInfo> fn)
        {
            if (TakeEndedFinals == null)
                return;
            var finals = TakeEndedFinals((slot, generation) =>
                snapshot.Slots.TryGetValue(slot, out var now) && (now.Generation != generation || now.ThreadId == 0));
            var ended = new List<(int Slot, bool Last, List<SlotEdge> Final)>();
            foreach (var (slot, generation, edges) in finals)
                if (NewlyRetired(slot, generation) && edges.Count > 0)
                    // Last: the thread the last analysis saw in the slot (its kind and counts are kept); else one that came after
                    // it (also two in a slot between two updates): a kind of its own, and the last one's counts stay for ForgetSlot.
                    ended.Add((slot, _generations.TryGetValue(slot, out uint seen) && seen == generation,
                        edges.Select(e => e.With(Canonical(e.Caller, symbols), Canonical(e.Callee, symbols), e.Count, e.Ticks)).ToList()));
            Retire(ended, snapshot, fn);
        }

        // Threads that ended (thread id 0 in their slot), each once: their final pair counts into their
        // kind's totals (the counts of their last analysis missed their last calls; a thread that
        // lived between two analyses had none). The table is read only while no new thread takes
        // the slot (SharedBlock.ReadEndedSlot); else the last analysis's counts stay (FlowAnalysis).
        void RetireEnded(BlockSnapshot snapshot, ISymbols symbols, Func<ulong, FunctionInfo> fn)
        {
            if (EndedSlot == null)
                return;
            var ended = new List<(int Slot, bool Last, List<SlotEdge> Final)>();
            foreach (var kv in snapshot.Slots)
            {
                // Once: if the table cannot be read (a new thread takes the slot), the analysis keeps
                // the cached counts (FlowAnalysis.Retire, in this update); read later, it counted twice.
                if (kv.Value.ThreadId != 0 || kv.Value.Generation == 0 || !NewlyRetired(kv.Key, kv.Value.Generation))
                    continue;
                if (EndedSlot(kv.Key) is not var (edges, generation) || generation != kv.Value.Generation || edges.Count == 0)
                    continue;
                // After the slots' generations are noted (ForgetSlot retired an earlier thread's counts): the last one's.
                ended.Add((kv.Key, true, edges.Select(e => e.With(Canonical(e.Caller, symbols), Canonical(e.Callee, symbols), e.Count, e.Ticks)).ToList()));
            }
            Retire(ended, snapshot, fn);
        }

        // Per slot: the name its thread was last shown with. The analysis (FlowAnalysis.KindOfSlot) rests under load: a thread that
        // came and ended meanwhile was named anew from its last pairs, when Windows does not tell any more who started it, and
        // its last calls went to another kind than the one shown.
        readonly Dictionary<int, string> _shownKinds = new Dictionary<int, string>();
        // The same per thread id, also after its end: who started a thread that still runs.
        readonly Dictionary<uint, string> _kindOfThread = new Dictionary<uint, string>();
        void RenameThreads(string before, string after)
        {
            foreach (uint thread in _kindOfThread.Where(kv => kv.Value == before).Select(kv => kv.Key).ToList())
                _kindOfThread[thread] = after;
        }
        /// <summary>The program's threads as Windows lists them (LiveSession, once a second; null: not known).</summary>
        public HashSet<uint>? RunningThreads
        {
            get => _runningThreads;
            set
            {
                _runningThreads = value;
                if (value != null)
                    _hadSlot.IntersectWith(value);
            }
        }
        HashSet<uint>? _runningThreads;
        // The threads that had a slot: one of them without a slot has ended, whatever Windows' list, up to a second old, says
        // (short threads that start others came as silent ones, each for a moment). Forgotten once a list is without them:
        // Windows gives the number to a new thread (after some thousand threads to every one), which was taken for ended.
        readonly HashSet<uint> _hadSlot = new HashSet<uint>();

        HashSet<uint>? ThreadsNow(BlockSnapshot snapshot)
        {
            if (RunningThreads == null)
                return null;
            var now = new HashSet<uint>(RunningThreads);
            now.ExceptWith(_hadSlot);
            now.UnionWith(snapshot.Slots.Values.Select(v => v.ThreadId)); // also those that came since
            return now;
        }

        void Retire(List<(int Slot, bool Last, List<SlotEdge> Final)> ended, BlockSnapshot snapshot, Func<ulong, FunctionInfo> fn)
        {
            if (ended.Count == 0)
                return;
            // The kinds of the threads that ended together, from all their pairs at once: a pool's workers are one kind
            // (SlotKinds; one by one, Taskflow's workers that ended before an update were two kinds). Each thread
            // under a number of its own (two of one slot were one, the second's calls in the first's kind), without its id:
            // Windows is not asked about it (SlotKinds, the pool's threads), another thread may have the id by now.
            const int Apart = FlowAnalysis.NoSlot; // above any slot
            var kinds = FlowAnalysis.SlotKinds(snapshot.WithEdges(ended.SelectMany((x, i) => x.Final.Select(e => new SlotEdge(Apart + i, 0,
                new RawEdge { Caller = e.Caller, Callee = e.Callee, Count = e.Count, Ticks = e.Ticks, LastObject = e.LastObject }))).ToList()), fn);
            for (int i = 0; i < ended.Count; i++)
            {
                var (slot, last, final) = ended[i];
                // Its calls since the last update (once: a thread is retired once): all of them for one no update saw.
                ulong retiredBefore = _retiredDelta;
                foreach (var g in final.GroupBy(e => (e.Caller, e.Callee)))
                {
                    ulong count = 0;
                    foreach (var e in g)
                        count += e.Count;
                    var key = (slot, g.Key.Caller, g.Key.Callee);
                    ulong seen = last && _previous.TryGetValue(key, out ulong before) ? before : 0;
                    _retiredDelta += count >= seen ? count - seen : 0;
                    RetiredCalls += count >= seen ? count - seen : 0;
                    if (last)
                        _previous.Remove(key);
                }
                ulong more = _retiredDelta - retiredBefore;
                uint thread = final.Count > 0 ? final[0].ThreadId : 0; // 0: not known
                if (thread != 0)
                    _hadSlot.Add(thread);
                string? kind = (last ? _flows.KindOfSlot(slot) ?? (_shownKinds.TryGetValue(slot, out var shown) ? shown : null) : null) ?? (kinds.TryGetValue(Apart + i, out var k) ? k : null);
                if (kind != null)
                {
                    CountFor(kind, more);
                    if (thread != 0 && (!last || !_shownKinds.ContainsKey(slot))) // no update saw it
                        _kindOfThread[thread] = kind;
                    _flows.RetireEnded(slot, kind, final, last);
                }
            }
        }

        // Kinds of slots with events whose thread no update saw (it started and ended between two):
        // from their pair tables, which stay until another thread takes the slot. They were left out.
        Dictionary<int, string>? EndedKinds(IReadOnlyList<SlotEvents> events, BlockSnapshot snapshot, ISymbols symbols,
            Dictionary<int, string> slotKinds, Func<ulong, FunctionInfo> fn)
        {
            if (EndedSlotEdges == null || _story == null)
                return null;
            // All of them at once: a pool's workers are one kind (SlotKinds), as in RetireEnded.
            var edges = new List<SlotEdge>();
            foreach (int slot in events.Where(e => e.Events.Length > 0).Select(e => e.Slot).Distinct())
                if (!slotKinds.ContainsKey(slot)) // its thread runs: its kind is known
                    edges.AddRange(EndedSlotEdges(slot).Select(e => new SlotEdge(FlowAnalysis.NoSlot + slot, 0,
                        new RawEdge { Caller = Canonical(e.Caller, symbols), Callee = Canonical(e.Callee, symbols), Count = e.Count, Ticks = e.Ticks, LastObject = e.LastObject })));
            if (edges.Count == 0)
                return null;
            var kinds = FlowAnalysis.SlotKinds(snapshot.WithEdges(edges), fn).ToDictionary(kv => kv.Key - FlowAnalysis.NoSlot, kv => kv.Value);
            return kinds.Count > 0 ? kinds : null;
        }

        public LiveModel(double tscPerSecond, ulong startTsc, ulong startFiletime)
        {
            _tscPerSecond = tscPerSecond;
            _story = new StoryBuilder(tscPerSecond, startTsc, startFiletime);
            FlowAnalysis.ForgetPools(); // another session: its lambdas are at other addresses
        }

        /// <param name="events">New call events while recording is on, otherwise null.</param>
        /// <param name="readAt">When the events were read (FILETIME, UTC); 0: now.</param>
        /// <param name="readTsc">... on the time stamp counter; 0: unknown (from readAt).</param>
        IReadOnlyList<ThreadCallTree> TimedCallTrees(Dictionary<int, string> slotKinds, Dictionary<int, uint> threadIds, Func<ulong, FunctionInfo> fn, long readAt, ulong readTsc)
        {
            using (Perf.Time("update: call trees"))
                return _story!.CallTrees(slotKinds, threadIds, fn, readAt, readTsc);
        }

        List<FlowView>? _lastFlows;
        // For tests (THREADINSIGHT_FLOWS_EVERY_UPDATE): the analysis of all pairs on every update, not by the clock (a replay
        // then gives the same trees every time: by the clock, its results came at other updates).
        internal double FlowsRest { get; set; } // for tests: at least so many seconds between two analyses, as under load
        static readonly bool FlowsEveryUpdate = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("THREADINSIGHT_FLOWS_EVERY_UPDATE"));
        double _flowsDt, _flowsSeconds;
        int _flowsRuns;
        internal int FlowsRuns => _flowsRuns; // for tests
        Dictionary<int, (uint Generation, string Kind)> _flowKinds = new Dictionary<int, (uint, string)>(); // the threads' names then
        readonly System.Diagnostics.Stopwatch _sinceFlows = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>The last update's time for its events alone (without the passes over all pairs): what an event costs.</summary>
        public double LastEventsMs { get; private set; }
        /// <summary>... of that, the story's (StoryBuilder.Process) alone.</summary>
        public double LastStoryMs { get; private set; }

        /// <summary>The program has ended: called in the next update once every function is named (its files can be closed).</summary>
        public Action? NamesTaken { get; set; }
        /// <summary>... with these functions, of events a later update takes.</summary>
        public IReadOnlyCollection<ulong>? NameBeforeEnd { get; set; }

        public ModelSnapshot Update(BlockSnapshot snapshot, ISymbols symbols, bool processExited, IReadOnlyList<SlotEvents>? events = null,
            long readAt = 0, ulong readTsc = 0, ulong completeTo = 0, ulong allReadTo = 0)
        {
            long started = DateTime.UtcNow.ToFileTimeUtc();
            double now = snapshot.Time;
            double dt = double.IsNaN(_previousTime) ? 0 : now - _previousTime;
            _previousTime = now;
            var changed = symbols.TakeChangedModules();
            if (changed.Count > 0)
                ForgetModules(changed);

            // A reloaded dll's functions under the addresses they had first (pairs that become the same
            // pair add up: a thread that called into the dll before and after the reload).
            // Only when a function is at another address than its first (a DLL loaded again): else every pair of every
            // thread went into a new table per update for nothing.
            bool moved = false;
            using (Perf.Time("update: canonical edges"))
            {
                foreach (var e in snapshot.Edges)
                    if (Canonical(e.Caller, symbols) != e.Caller || Canonical(e.Callee, symbols) != e.Callee)
                    {
                        moved = true;
                        break;
                    }
                if (moved)
                {
                    var edges = new Dictionary<(int, ulong, ulong), SlotEdge>();
                    foreach (var e in snapshot.Edges)
                    {
                        ulong caller = Canonical(e.Caller, symbols), callee = Canonical(e.Callee, symbols);
                        var key = (e.Slot, caller, callee);
                        edges[key] = edges.TryGetValue(key, out var same) ? same.With(caller, callee, same.Count + e.Count, same.Ticks + e.Ticks) : e.With(caller, callee, e.Count, e.Ticks);
                    }
                    snapshot = snapshot.WithEdges(edges.Values.ToList());
                }
            }
            if (events != null)
                foreach (var slot in events)
                    for (int i = 0; i < slot.Events.Length; i++)
                        slot.Events[i].Function = Canonical(slot.Events[i].Function, symbols);

            using (Perf.Time("update: retire ended"))
                RetireTaken(snapshot, symbols, a => Function(a, symbols));
            // A slot another thread took over (its old thread ended): the runtime cleared its pairs;
            // forget what was known about the old thread there.
            foreach (var kv in snapshot.Slots)
            {
                if (_generations.TryGetValue(kv.Key, out uint generation) && generation != kv.Value.Generation)
                    ForgetSlot(kv.Key);
                _generations[kv.Key] = kv.Value.Generation;
                _hadSlot.Add(kv.Value.ThreadId);
            }

            ulong totalDelta = 0;
            FunctionInfo Fn(ulong address) => Function(address, symbols);
            Dictionary<int, string> slotKinds;
            using (Perf.Time("update: slot kinds"))
            {
                slotKinds = FlowAnalysis.SlotKinds(snapshot, Fn);
                // Two functions of one name told apart meanwhile: the first one's threads have its old name still.
                if (_renamesNow.Count > 0)
                    slotKinds = FlowAnalysis.SlotKinds(snapshot, Fn);
            }
            foreach (var (before, after) in _renamesNow)
            {
                _flows.RenameKind(before, after);
                foreach (int slot in _shownKinds.Where(kv => kv.Value == before).Select(kv => kv.Key).ToList())
                    _shownKinds[slot] = after;
                RenameThreads(before, after);
                // Its calls/s too: they started again from 0 under the new name.
                if (_kindRates.TryGetValue(before, out double rate) && _kindRates.Remove(before))
                    _kindRates[after] = (_kindRates.TryGetValue(after, out double has) ? has : 0) + rate;
                if (_kindDelta.TryGetValue(before, out ulong made) && _kindDelta.Remove(before))
                    CountFor(after, made);
            }
            _story.FunctionsRenamed.AddRange(_renamesNow);
            _renamesNow.Clear();
            var startupSlots = new HashSet<int>(snapshot.Edges.Select(e => e.Slot));
            startupSlots.ExceptWith(slotKinds.Keys);
            (uint Thread, string? Kind) starting = default;
            if (MainThread.Thread != 0)
                foreach (var kv in snapshot.Slots)
                    if (kv.Value.ThreadId == MainThread.Thread)
                    {
                        if (MainThread.Main != 0)
                        {
                            string main = Fn(MainThread.Main).Display;
                            slotKinds[kv.Key] = main;
                            startupSlots.Remove(kv.Key);
                            if (!_mainRan && !(_mainRan = snapshot.Edges.Any(e => e.Slot == kv.Key && Fn(e.Callee).Display == main)))
                                starting = (MainThread.Thread, main);
                        }
                        else if (startupSlots.Contains(kv.Key))
                            starting = (MainThread.Thread, null);
                    }
            // A thread named otherwise: its calls are counted for that name at once (the story moves them in this update).
            // After the main thread has main's name: before it, a main without hooks (only a DLL has them) had another name in
            // every update, and the analysis of all pairs ran each time.
            bool named = false;
            foreach (var kv in slotKinds)
            {
                _shownKinds[kv.Key] = kv.Value;
                uint its = snapshot.Slots.TryGetValue(kv.Key, out var at) ? at.Generation : 0;
                if (its != 0 && at.ThreadId != 0)
                    _kindOfThread[at.ThreadId] = kv.Value;
                named |= _flowKinds.TryGetValue(kv.Key, out var was) && was.Generation == its && was.Kind != kv.Value;
            }
            using (Perf.Time("update: rate"))
            foreach (var e in snapshot.Edges)
            {
                var key = (e.Slot, e.Caller, e.Callee);
                _previous.TryGetValue(key, out ulong before);
                ulong more = e.Count >= before ? e.Count - before : 0;
                totalDelta += more;
                _previous[key] = e.Count;
                if (more > 0 && slotKinds.TryGetValue(e.Slot, out var its))
                    CountFor(its, more);
            }

            _flows.ExactWaits = Os != null;
            _flows.TimerName = Os == null ? null : TimerName;
            _flows.WaitAnswers = _story?.WaitAnswers;
            _story!.StartupSlots = startupSlots;
            _story.CallerOf = _flows.CallerOf;
            _story.KnownCall = _flows.Calls;
            _story.PairOf = _flows.Pair;
            _story.SlotPairOf = _flows.SlotPair;
            _story.IsMuted = Os != null ? IsMutedNow : (Func<ulong, bool>?)null;
            _flows.IsMuted = _story.IsMuted;
            _flows.IsSignal = Os != null ? Os.IsSignal : (Func<ulong, bool>?)null;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using (Perf.Time("update: retire ended"))
                RetireEnded(snapshot, symbols, Fn);
            if (NamesTaken != null)
            {
                using (Perf.Time("update: all names (program ended)"))
                {
                    foreach (var e in snapshot.Edges)
                    {
                        if (e.Caller != 0)
                            Fn(e.Caller);
                        if (e.Callee != 0)
                            Fn(e.Callee);
                    }
                    // This update's events too: of a thread that ended, and whose pair table is gone (else its overloads and
                    // lambdas were told apart after the files were closed: by file, not by parameters).
                    var called = new HashSet<ulong>(NameBeforeEnd ?? Enumerable.Empty<ulong>());
                    if (events != null)
                        foreach (var slot in events)
                            foreach (var e in slot.Events)
                                called.Add(e.Function);
                    foreach (ulong f in called)
                        if (f != 0)
                            Fn(Canonical(f, symbols));
                    // And where threads were started.
                    if (Os != null)
                        foreach (var start in Os.ReadThreadStarts())
                            foreach (ulong f in StartPlace(start.Key, start.Value.Frames, symbols))
                                Fn(f);
                }
                NamesTaken();
                (NamesTaken, NameBeforeEnd) = (null, null);
            }
            // With the last calls of the threads that ended (their pairs are no longer in the snapshot: a program of short
            // threads showed 248 calls/s for 400,000).
            Perf.Count("rate: calls of running threads", (long)totalDelta);
            Perf.Count("rate: last calls of ended threads", (long)_retiredDelta);
            totalDelta += _retiredDelta;
            _retiredDelta = 0;
            _totalRate = dt > 0 ? Smooth(_totalRate, totalDelta / dt) : 0;
            if (dt > 0)
                foreach (string kind in _kindRates.Keys.Concat(_kindDelta.Keys).Distinct().ToList())
                {
                    double rate = Smooth(_kindRates.TryGetValue(kind, out double was) ? was : 0, (_kindDelta.TryGetValue(kind, out ulong made) ? made : 0) / dt);
                    if (rate < 0.01)
                        _kindRates.Remove(kind);
                    else
                        _kindRates[kind] = rate;
                }
            _kindDelta.Clear();
            // At most a quarter of the time: it goes over all pairs of all threads (MariaDB under load: 1.4 s an update,
            // as long as its events). Its rates and hot functions change slowly; between its runs the last result,
            // its rates over the time since. A small program: every update, as before (milliseconds).
            _flowsDt += dt;
            if (_lastFlows == null || _flowsRuns < 3 || named || processExited || events == null || FlowsEveryUpdate || _sinceFlows.Elapsed.TotalSeconds >= Math.Max(4 * _flowsSeconds, FlowsRest))
            {
                var flowsClock = System.Diagnostics.Stopwatch.StartNew();
                using (Perf.Time("update: flows"))
                    _lastFlows = _flows.Analyze(snapshot, slotKinds, Fn, _tscPerSecond, _flowsDt);
                // The pair tables are read after the events (LiveSession): what they count is up to the events' read at
                // least. Not known (0: no time stamp counter, or the program ended and all its events read): all.
                _story.PairTsc = readTsc != 0 ? readTsc : ulong.MaxValue;
                _flowsSeconds = flowsClock.Elapsed.TotalSeconds;
                _sinceFlows.Restart();
                _flowsDt = 0;
                _flowsRuns++;
                _flowKinds = slotKinds.ToDictionary(kv => kv.Key, kv => (snapshot.Slots.TryGetValue(kv.Key, out var at) ? at.Generation : 0, kv.Value));
            }
            var flows = _lastFlows;
            double flowsMs = clock.Elapsed.TotalMilliseconds;

            StoryView? story = null;
            if (events != null)
            {
                using (Perf.Time("update: handles"))
                    _story.SetHandles(Os?.Handles);
                _story.HandleAt = Os != null ? Os.HandleAt : null;
                foreach (var f in _flows.HotFunctions)
                    _muted.Add(f);
                // Also the ones the runtime or the drainer muted (a burst at the start): a thread that calls them later never had an
                // event of them, and their calls were in no row and in no sum.
                // Only own functions: muted library helpers (string, container) are not worth a line.
                using (Perf.Time("update: muted callees"))
                _story.SetMutedCallees(snapshot.Edges.Where(e => e.Caller != 0 && (_muted.Contains(e.Callee) || Os != null && IsMutedNow(e.Callee)) && !Fn(e.Callee).IsLibrary && Fn(e.Callee).Os == OsKind.None)
                    .GroupBy(e => e.Caller).ToDictionary(g => g.Key, g => g.Select(e => e.Callee).Distinct().ToList()));
                // What each function calls by the runtime's pair table (any depth): the calls not recorded.
                using (Perf.Time("update: pair callees"))
                _story.SetPairCallees(snapshot.Edges.Where(e => e.Caller != 0 && e.Callee != 0)
                    .GroupBy(e => e.Caller).ToDictionary(g => g.Key, g => g.GroupBy(e => e.Callee).Select(x => (x.Key, (long)x.Sum(e => (long)e.Count))).ToList()));
                var storyClock = System.Diagnostics.Stopwatch.StartNew();
                using (Perf.Time("update: story events"))
                _story.Process(events, slotKinds, Fn, EndedKinds(events, snapshot, symbols, slotKinds, Fn),
                    snapshot.Slots.ToDictionary(kv => kv.Key, kv => kv.Value.Generation), snapshot.UnavailableSlots, completeTo, allReadTo);
                foreach (var (before, after) in _story.TakeKindsGone())
                {
                    Renamed(before, after, true);
                    RenameThreads(before, after); // the ended ones: no update names them again
                }
                LastStoryMs = storyClock.Elapsed.TotalMilliseconds;
                using (Perf.Time("update: mute for losses"))
                    MuteForLosses(events);
                double processMs = clock.Elapsed.TotalMilliseconds;
                LastEventsMs = processMs - flowsMs;
                var threadIds = new Dictionary<int, uint>(); // per slot; 0: its thread ended
                foreach (var e in snapshot.Edges)
                    threadIds[e.Slot] = e.ThreadId;
                foreach (var kv in snapshot.Slots)
                    threadIds[kv.Key] = kv.Value.ThreadId;
                if (readAt == 0)
                    readAt = DateTime.UtcNow.ToFileTimeUtc();
                IReadOnlyList<(string, ulong)> topRecorded;
                IReadOnlyList<(string, bool, bool, ulong)> topEvents;
                using (Perf.Time("update: top events"))
                {
                    topRecorded = _story.TopRecorded(Fn);
                    topEvents = _story.TopEvents(Fn);
                }
                // After the events: the owners of the locks that are waited for now.
                using (Perf.Time("update: lock owners"))
                    if (Os != null)
                        _story.SetLockOwners(Os.ReadLockOwners(_story.SectionsWaitedFor(Fn)));
                var callTrees = TimedCallTrees(slotKinds, threadIds, Fn, readAt, readTsc);
                double treesMs = clock.Elapsed.TotalMilliseconds;
                IReadOnlyList<CallTreeLink> links;
                using (Perf.Time("update: call tree links"))
                    links = _story.CallTreeLinks(Fn);
                Dictionary<uint, ThreadStart> starts;
                using (Perf.Time("update: thread starts"))
                    starts = Os?.ReadThreadStarts().ToDictionary(kv => kv.Key, kv => new ThreadStart
                    {
                        Creator = kv.Value.Creator,
                        Site = StartPlace(kv.Key, kv.Value.Frames, symbols).Select(Fn).FirstOrDefault(f => !f.IsLibrary && f.Os == OsKind.None)?.Display,
                        Loading = kv.Value.Loading,
                        CreatorKind = _kindOfThread.TryGetValue(kv.Value.Creator, out var kind) ? kind : null,
                    }) ?? new Dictionary<uint, ThreadStart>();
                story = new StoryView(true, _story.LostEvents)
                {
                    UnknownKindEvents = _story.UnknownKindEvents,
                    StartupOnlyEvents = _story.StartupOnlyEvents,
                    HeldEvents = _story.HeldEvents,
                    WakesTooLate = _story.WakesTooLate,
                    Renamed = _renamedShown ??= _renamed.ToArray(),
                    Renames = _renames,
                    Muted = Os?.MutedCount ?? 0,
                    MutedMax = Os?.MutedMax ?? 0,
                    TopRecorded = topRecorded,
                    TopEvents = topEvents,
                    StartNote = StartNote,
                    LostByKind = new Dictionary<string, ulong>(_story.LostByKind as Dictionary<string, ulong> ?? new Dictionary<string, ulong>()),
                    CallTrees = callTrees,
                    StartupCalls = _story.StartupCalls(Fn),
                    Timing = $"flows {flowsMs:N0} ms, {events.Sum(e => (long)e.Events.Length):N0} events {processMs - flowsMs:N0} ms, call trees {treesMs - processMs:N0} ms; recorded to depth {(RecordDepth == int.MaxValue ? "-" : RecordDepth.ToString())}",
                    // From the read; after the end readAt is the end's moment (the trees show that), not
                    // the read: the time since the end was taken for the update's ("2,306 ms").
                    UpdateMs = (DateTime.UtcNow.ToFileTimeUtc() - (processExited ? started : readAt)) / 1e4,
                    ClockErrorMs = _story.ClockErrorMs,
                    StateAt = _story.StateTime,
                    CallTreeLinks = links,
                    ModuleOrder = symbols.ModuleOrder,
                    ThreadStarts = starts,
                    RunningThreads = ThreadsNow(snapshot),
                    Starting = starting,
                    CallRates = new Dictionary<string, double>(_kindRates, StringComparer.Ordinal),
                };
            }
            return new ModelSnapshot(_totalRate, snapshot.SlotsUsed, snapshot.ActiveThreads, snapshot.Dropped, processExited, flows, story)
                { OverflowThreads = snapshot.OverflowThreads, SplitThreads = _story.SplitThreads, StateAt = readAt != 0 ? readAt : started, MadeAt = DateTime.UtcNow.ToFileTimeUtc() };
        }

        // The calls of each thread kind since the last update, and per second (as the total rate: with library calls and the last
        // calls of the threads that ended; the kinds' rates add up to it, but for threads without a kind yet).
        readonly Dictionary<string, ulong> _kindDelta = new Dictionary<string, ulong>(StringComparer.Ordinal);
        readonly Dictionary<string, double> _kindRates = new Dictionary<string, double>(StringComparer.Ordinal);
        void CountFor(string kind, ulong calls) => _kindDelta[kind] = (_kindDelta.TryGetValue(kind, out ulong n) ? n : 0) + calls;

        void ForgetSlot(int slot)
        {
            foreach (var key in _previous.Keys.Where(k => k.Slot == slot).ToList())
                _previous.Remove(key);
            _flows.ForgetSlot(slot);
            _shownKinds.Remove(slot);
            _story?.ForgetSlot(slot);
        }

        // Functions shown by one name (overloads Read(Inputs) and Read(Outputs), template instances,
        // static functions of two files) would look like one function in every view: when a second
        // one shows up, both get what tells them apart (a third one too, and so on).
        readonly Dictionary<ulong, FunctionSymbol> _symbolOf = new Dictionary<ulong, FunctionSymbol>(); // per identity, as resolved

        FunctionInfo FromSymbol(ulong address, FunctionSymbol symbol, ISymbols symbols)
        {
            if (symbol.Resolved)
                _symbolOf[address] = symbol;
            var info = FunctionInfo.From(symbol, symbols.ClassOfFunction);
            if (!symbol.Resolved || info.IsLibrary)
                return info;
            // By name across modules too: a thread function of the same name in two DLLs made one
            // thread kind (and one tree) of both; told apart by their modules then.
            string key = info.Display;
            if (!_byDisplay.TryGetValue(key, out ulong first))
            {
                _byDisplay[key] = address;
                return info;
            }
            // The other one's symbol as it was made (its address may hold another build's function now:
            // resolved again, both builds' Plugin_Start were named after the new one's file).
            var other = _symbolOf.TryGetValue(first, out var made) ? made : symbols.Resolve(RealAddress(first));
            if (_functions.TryGetValue(first, out var firstInfo) && firstInfo.Distinction.Length == 0)
            {
                string before = firstInfo.Display;
                firstInfo.Distinguish(Apart(other, symbol));
                OnlyOne(firstInfo, first, other);
                Renamed(before, firstInfo.Display);
                FunctionInfo.Changed(); // a name shown before changes: the trees with it are built again (not for the new one: in none yet)
            }
            info.Distinguish(Apart(symbol, other));
            OnlyOne(info, address, symbol);
            return info;
            // Two catch blocks of one function (the same file and parameters): by their lines, of a template's instances also by
            // their arguments.
            string Apart(FunctionSymbol one, FunctionSymbol another) =>
                info.Kind != CallKind.Normal && one.Module == another.Module && one.SourceFile == another.SourceFile && one.SourceLine > 0
                    ? SymbolResolver.ArgumentsApart(one, another) + $" [line {one.SourceLine}]" : symbols.Distinction(one, another);
            // Blocks and lambdas still named alike (two on one line): numbered. Not the copies of one: a static function of a
            // header has one in each file, one and the same for the reader (so for any other function).
            void OnlyOne(FunctionInfo named, ulong at, FunctionSymbol its)
            {
                if (named.Kind == CallKind.Normal && !named.IsLambda || its.ModuleBase == 0)
                    return;
                string distinction = named.Distinction;
                (string, ulong, uint) Key() => (named.Display, its.ModuleBase, its.ModuleStamp); // among those of its build
                for (int n = 2; _apart.TryGetValue(Key(), out ulong has) && has != at && _symbolOf.TryGetValue(has, out var taken) && !IsCopy(taken, its); n++)
                    named.Distinguish(distinction + " #" + n);
                _apart[Key()] = at;
            }
        }
        static bool IsCopy(FunctionSymbol one, FunctionSymbol another) =>
            one.CompilerName == another.CompilerName && one.SourceFile == another.SourceFile && one.SourceLine == another.SourceLine &&
            !(one.Unit is string unit && unit == another.Unit); // twice in one .cpp: two functions (overloads a macro writes on one line)
        readonly Dictionary<(string Name, ulong Module, uint Stamp), ulong> _apart = new Dictionary<(string, ulong, uint), ulong>(); // the blocks and lambdas told apart, by the name shown
        readonly Dictionary<string, ulong> _byDisplay = new Dictionary<string, ulong>(StringComparer.Ordinal);

        // Names shown that changed (StoryView.Renamed). The left pane kept the kind "Poll" it had seen as an
        // ended kind once its function was told apart ("Poll [legacy]"): a kind without a tree, a click on it showed no
        // box.
        // kindOnly: threads named after another function now; no function has another name.
        void Renamed(string old, string now, bool kindOnly = false)
        {
            if (old == now)
                return;
            _renames++;
            if (!kindOnly)
                _renamesNow.Add((old, now));
            if (_renamed.Count == MaxRenamed) // a view is never so many behind
                _renamed.RemoveRange(0, MaxRenamed / 2);
            _renamed.Add((old, now, kindOnly));
            _renamedShown = null;
        }
        const int MaxRenamed = 10_000;
        readonly List<(string Old, string Now)> _renamesNow = new List<(string, string)>(); // since the last update named its threads
        long _renames;
        readonly List<(string Old, string Now, bool Threads)> _renamed = new List<(string, string, bool)>();
        (string, string, bool)[]? _renamedShown;

        static double Smooth(double previous, double current) => previous * 0.4 + current * 0.6;

        FunctionInfo Function(ulong address, ISymbols symbols)
        {
            if (_functions.TryGetValue(address, out var info))
            {
                // Without a name so far (its DLL's symbols not loaded yet): the resolver tries again.
                if (_unresolved.Count == 0 || !_unresolved.Contains(address))
                    return info;
                var symbol = symbols.Resolve(RealAddress(address));
                if (!symbol.Resolved)
                    return info;
                _unresolved.Remove(address);
                FunctionInfo.Changed(); // named now: the trees that showed it without its name are built again
                var named = _functions[address] = FromSymbol(address, symbol, symbols);
                Renamed(info.Display, named.Display);
                return named;
            }
            if (Os != null && Os.Apis.TryGetValue(address, out var api))
                return _functions[address] = FunctionInfo.ForOs(api.Name, api.Kind);
            var resolved = symbols.Resolve(RealAddress(address));
            if (!resolved.Resolved)
                _unresolved.Add(address);
            return _functions[address] = FromSymbol(address, resolved, symbols);
        }
        readonly HashSet<ulong> _unresolved = new HashSet<ulong>(); // functions without a name yet

        /// <summary>
        /// The program's first thread and its main function (SymbolResolver.ProgramMain; 0: not known), for a program recorded
        /// from its start: the thread is main's from its first call on. Named only once main ran, the main thread was on no page
        /// while the global objects were made (seconds in a large program; the threads of its DLLs were shown meanwhile).
        /// </summary>
        public (uint Thread, ulong Main) MainThread { get; set; }
        bool _mainRan;

        /// <summary>How the recording began (see LiveSession.StartNote).</summary>
        public string? StartNote { get; set; }

        /// <summary>The program's hooked OS functions and named handles (null: runtime without OS hooks).</summary>
        public IOsState? Os { get; set; }

        // A waitable timer's name as named last (null once it is closed: its value may be another object's now).
        // From the handle table, which a recording keeps update by update (a query of the naming log was
        // answered in a replay with its last answer for all updates).
        string? TimerName(ulong handle) =>
            Os != null && Os.Handles.TryGetValue(handle, out var named) && named.Kind == HandleKind.Timer && !named.Closed ? named.Name : null;
    }
}
