// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    /// <summary>One kind of thread (all threads that start in the same function) seen as a flow:
    /// event it waits for, processing, and objects it shares with other flows.</summary>
    public sealed class FlowView
    {
        public FlowView(string key, int threads, int activeThreads, string? eventText, double eventRate, double eventWaitNs,
            double callRate, IReadOnlyList<(string Lifeline, ulong Calls)> processing,
            IReadOnlyList<(string Lifeline, IReadOnlyList<string> OtherFlows)> sharedWith)
        {
            Key = key;
            Threads = threads;
            ActiveThreads = activeThreads;
            EventText = eventText;
            EventRate = eventRate;
            EventWaitNs = eventWaitNs;
            CallRate = callRate;
            Processing = processing;
            SharedWith = sharedWith;
        }

        public string Key { get; }              // the thread's first own function, e.g. "net::DataSource::start (lambda)"
        public int Threads { get; }             // thread slots of this kind (ended threads' slots are reused)
        public int ActiveThreads { get; }       // slots that made calls since the last snapshot
        public string? EventText { get; }       // where the thread waits, e.g. "S7DataSource::waitFor"; null: never waits
        public double EventRate { get; }        // waits per second, smoothed
        public double EventWaitNs { get; }      // average wait
        public double CallRate { get; }         // hooked calls/s in this flow (own code)
        public IReadOnlyList<(string Lifeline, ulong Calls)> Processing { get; } // own lifelines used, most calls first
        public IReadOnlyList<(string Lifeline, IReadOnlyList<string> OtherFlows)> SharedWith { get; } // same object used by other flows
    }

    /// <summary>
    /// Splits the recorded calls into flows, one per thread kind:
    /// - kind: the first own function a thread runs (thread entry code of the library is skipped);
    /// - event: the function where the flow spends most time in the function itself (waiting in
    ///   the OS or a sleep), at least MinWaitNs per call;
    /// - endpoints (data paths): classes whose methods spend at least MinIoNs per call outside the
    ///   program (OS calls such as network and file I/O), or that a flow waits on;
    /// - shared with: classes whose same object (`this`) both flows used in the last RecentSeconds.
    ///   Value objects on a thread's stack never match, objects that threads exchange data through do.
    /// </summary>
    internal sealed class FlowAnalysis
    {
        const double MinWaitNs = 50_000;
        const double MinIoNs = 100_000; // time outside the program per call that makes a class an endpoint
        const ulong MinObjectAddress = 0x10000;
        const int MaxObjects = 50_000;
        const double RecentSeconds = 30; // both flows must have used the object this recently

        readonly Dictionary<(string Kind, ulong Function), ulong> _previousCalls = new Dictionary<(string, ulong), ulong>();
        readonly Dictionary<string, double> _eventRate = new Dictionary<string, double>();
        readonly Dictionary<string, double> _callRate = new Dictionary<string, double>();
        // Object -> flows that used it, with the time of the last use.
        readonly Dictionary<(string Lifeline, ulong Object), Dictionary<string, double>> _objects =
            new Dictionary<(string, ulong), Dictionary<string, double>>();
        readonly Dictionary<(int Slot, ulong Caller, ulong Callee), ulong> _previousEdgeCounts = new Dictionary<(int, ulong, ulong), ulong>();
        bool _firstSnapshot = true;

        // For the story: per flow the own function its threads wait in (e.g. BlockingQueue::pop),
        // the I/O classes, and the names of objects threads share.
        readonly Dictionary<string, ulong> _waitOwners = new Dictionary<string, ulong>();
        public IReadOnlyDictionary<string, ulong> WaitOwners => _waitOwners;
        // Threads that never wait (CPU bound): the function their main loop calls round after round.
        readonly Dictionary<string, ulong> _cycleOwners = new Dictionary<string, ulong>();
        public IReadOnlyDictionary<string, ulong> CycleOwners => _cycleOwners;

        // Per thread kind and function: the caller that calls it most (the call trees put calls whose
        // callers were not recorded below it).
        readonly Dictionary<(string Kind, ulong Callee), ulong> _callers = new Dictionary<(string, ulong), ulong>();
        public ulong CallerOf(string kind, ulong callee) => _callers.TryGetValue((kind, callee), out ulong c) ? c : 0;
        HashSet<(string Kind, ulong Caller, ulong Callee)> _edges = new HashSet<(string, ulong, ulong)>();
        public bool Calls(string kind, ulong caller, ulong callee) => _edges.Contains((kind, caller, callee));
        Dictionary<(string Kind, ulong Caller, ulong Callee), (ulong Count, ulong Ticks)> _pairs = new Dictionary<(string, ulong, ulong), (ulong, ulong)>();
        /// <summary>Calls and ticks of a caller → callee pair in a kind (all its threads), as the runtime counted them.</summary>
        public (ulong Count, ulong Ticks) Pair(string kind, ulong caller, ulong callee) => _pairs.TryGetValue((kind, caller, callee), out var p) ? p : default;
        Dictionary<(int Slot, ulong Caller, ulong Callee), (ulong Count, ulong Ticks)> _slotPairs = new Dictionary<(int, ulong, ulong), (ulong, ulong)>();
        /// <summary>The same for one thread (slot): a thread's own tree shows its own calls, not its kind's.</summary>
        public (ulong Count, ulong Ticks) SlotPair(int slot, ulong caller, ulong callee) => _slotPairs.TryGetValue((slot, caller, callee), out var p) ? p : default;
        /// <summary>Own functions called more than HotCallsPerSecond times per second in some flow.</summary>
        public IReadOnlyCollection<ulong> HotFunctions { get; private set; } = Array.Empty<ulong>();
        const double HotCallsPerSecond = 2000;
        // Signals (SetEvent, notify_one) are muted only when they would flood the rings: their events say who woke whom.
        // Muted, the runtime still records some of those that may have woken a thread (lv::Thin in lv_os.h).
        const double HotSignalsPerSecond = 250_000;
        /// <summary>An OS function that may be muted (IOsState.IsSignal); null: none.</summary>
        public Func<ulong, bool>? IsSignal { get; set; }
        /// <summary>Muted in the runtime now.</summary>
        public Func<ulong, bool>? IsMuted { get; set; }
        /// <summary>Library functions that could be muted when events are still lost (each below
        /// HotCallsPerSecond, but hundreds of them: Debug STL helpers of a header-only library), most
        /// called first; not OS calls, waits' owners, nor a function that makes OS calls itself (its
        /// waits would lose their caller).</summary>
        public IReadOnlyList<(ulong Function, double CallsPerSecond)> MuteCandidates { get; private set; } = Array.Empty<(ulong, double)>();
        /// <summary>The runtime hooks the OS: waits are known exactly (only OS waits count as waits).</summary>
        public bool ExactWaits { get; set; }
        /// <summary>The name of a waitable timer by its handle as named now (null: not a timer, or closed): a wait on a timer says so
        /// ("… → WaitForSingleObject (timer every 50 ms)").</summary>
        public Func<ulong, string?>? TimerName { get; set; }

        /// <summary>
        /// From the story (it sees the calls in order): per thread kind and OS wait function, how
        /// often the wait was for an answer to the thread's own request, of all waits counted.
        /// </summary>
        public IReadOnlyDictionary<(string Kind, ulong Wait), (int Answers, int Total)>? WaitAnswers { get; set; }

        const int MinWaitsCounted = 20;

        // null: not known (yet); true: mostly waits for answers to its own requests.
        bool? IsAnswerWait(string kind, ulong wait) =>
            WaitAnswers != null && WaitAnswers.TryGetValue((kind, wait), out var n) && n.Total >= MinWaitsCounted
                ? n.Answers * 3 >= n.Total * 2
                : (bool?)null;

        // null: not known (yet); true: the thread waits only for answers (a test loop: request, wait,
        // request, wait); false: it also waits for work.
        bool? OnlyAnswers(string kind)
        {
            var known = WaitAnswers?.Keys.Where(k => k.Kind == kind).Select(k => IsAnswerWait(kind, k.Wait)).Where(a => a != null).ToList();
            return known == null || known.Count == 0 ? (bool?)null : known.All(a => a == true);
        }
        /// <summary>Call depth of each flow's wait call (thread root = 1), estimated from the call graph.</summary>
        public int MaxWaitDepth { get; private set; }
        readonly HashSet<ulong> _ioFunctions = new HashSet<ulong>(); // methods whose single calls take long outside the program
        public ICollection<ulong> IoFunctions => _ioFunctions;

        /// <summary>A new thread has the slot: its counts start again.</summary>
        HashSet<int> _unavailableBefore = new HashSet<int>(); // slots the last analysis could not read

        public void ForgetSlot(int slot)
        {
            foreach (var key in _previousEdgeCounts.Keys.Where(k => k.Slot == slot).ToList())
                _previousEdgeCounts.Remove(key);
            s_settled.TryRemove(slot, out _);
            s_startedBy.TryRemove(slot, out _);
            Retire(slot); // another thread has it: the old thread's pairs stay in its kind's totals
        }

        // An ended thread's pairs (its last counts), kept in its kind's pair totals: the merged trees
        // keep what it did, and their muted frames take their calls from these totals (without them,
        // a pool's muted counts fell back to the few recorded calls when its threads ended).
        readonly Dictionary<(string Kind, ulong Caller, ulong Callee), (ulong Count, ulong Ticks)> _endedPairs =
            new Dictionary<(string, ulong, ulong), (ulong, ulong)>();
        Dictionary<int, (string Kind, List<(ulong Caller, ulong Callee, ulong Count, ulong Ticks)> Pairs)> _lastSlotPairs =
            new Dictionary<int, (string, List<(ulong, ulong, ulong, ulong)>)>();

        /// <summary>A kind's function is shown by another name now: its counts go on under that.</summary>
        public void RenameKind(string old, string now)
        {
            foreach (var key in _endedPairs.Keys.Where(k => k.Kind == old).ToList())
            {
                var had = _endedPairs[key];
                _endedPairs.Remove(key);
                _endedPairs.TryGetValue((now, key.Caller, key.Callee), out var sum);
                _endedPairs[(now, key.Caller, key.Callee)] = (sum.Count + had.Count, sum.Ticks + had.Ticks);
            }
            foreach (int slot in _lastSlotPairs.Where(kv => kv.Value.Kind == old).Select(kv => kv.Key).ToList())
                _lastSlotPairs[slot] = (now, _lastSlotPairs[slot].Pairs);
        }

        /// <summary>The kind its last analysis gave a slot's thread (null: none).</summary>
        public string? KindOfSlot(int slot) => _lastSlotPairs.TryGetValue(slot, out var last) ? last.Kind : null;

        /// <summary>
        /// An ended thread's final pairs (read from its slot after its end) into its kind's totals,
        /// in place of what the last analysis saw: its calls since then counted too, and a thread that
        /// lived between two analyses at all. last: the thread the last analysis saw in the slot (its counts are replaced);
        /// else one after it (those stay, ForgetSlot retires them).
        /// </summary>
        public void RetireEnded(int slot, string kind, IEnumerable<SlotEdge> final, bool last = true)
        {
            foreach (var e in final)
            {
                _endedPairs.TryGetValue((kind, e.Caller, e.Callee), out var sum);
                _endedPairs[(kind, e.Caller, e.Callee)] = (sum.Count + e.Count, sum.Ticks + e.Ticks);
            }
            if (last)
                _lastSlotPairs.Remove(slot);
        }

        // Fallback: the counts of its last analysis (its slot was taken by another thread before its
        // end was seen; the table is that one's now).
        void Retire(int slot)
        {
            if (!_lastSlotPairs.TryGetValue(slot, out var last))
                return;
            foreach (var p in last.Pairs)
            {
                _endedPairs.TryGetValue((last.Kind, p.Caller, p.Callee), out var sum);
                _endedPairs[(last.Kind, p.Caller, p.Callee)] = (sum.Count + p.Count, sum.Ticks + p.Ticks);
            }
            _lastSlotPairs.Remove(slot);
        }

        /// <summary>The kind of each thread slot: the first own function its main root reaches.</summary>
        public static Dictionary<int, string> SlotKinds(BlockSnapshot snapshot, Func<ulong, FunctionInfo> function)
        {
            var result = new Dictionary<int, string>();
            var pools = new Dictionary<ulong, List<(int Slot, List<ulong> Work)>>();
            LearnPoolCallbacks(snapshot.Edges, function);
            foreach (var slot in snapshot.Edges.GroupBy(e => e.Slot))
                if (KindOf(slot.ToList(), function, out ulong lambda, out var work) is string kind)
                {
                    result[slot.Key] = kind;
                    if (lambda != 0)
                    {
                        if (!pools.TryGetValue(lambda, out var pool))
                            pools[lambda] = pool = new List<(int, List<ulong>)>();
                        pool.Add((slot.Key, work));
                    }
                }
            // A pool: threads a library's lambda started, which reach different functions of it (Taskflow's workers:
            // _wait_for_task on one, _invoke on another, by the one with the most calls below). Named after the lambda,
            // one kind: by what each ran, one pool was two or three kinds, each its own box. A lambda that
            // runs one function (spdlog's worker_loop_, a test's FlushLoop) keeps that name.
            // Kept for the session (s_pools): a worker that ends or is left alone keeps the pool's name, as one named from its
            // events alone (one by one, a pool's name came and went with its other workers).
            foreach (var pool in pools)
                if (s_pools.ContainsKey(pool.Key) || pool.Value.Count >= 2 && pool.Value.SelectMany(p => p.Work).Distinct().Count() >= 2)
                {
                    s_pools.TryAdd(pool.Key, 0);
                    foreach (var (slot, _) in pool.Value)
                        result[slot] = PoolKind(pool.Key, function);
                }
            return result;
        }

        // The library lambdas found to start pools (SlotKinds), for this session (the addresses are its process's).
        static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, byte> s_pools = new System.Collections.Concurrent.ConcurrentDictionary<ulong, byte>();
        /// <summary>A new session (another process, a recording): the pools found are forgotten.</summary>
        public static void ForgetPools()
        {
            s_pools.Clear();
            s_poolCallbacks.Clear();
            s_startedBy.Clear();
            StartedByWindows = null;
            s_settled.Clear();
            s_settledFirst.Clear();
        }

        // Whether Windows started a thread for its pool, by thread id (null: not known, it ended). Set for a live process after
        // ForgetPools. Asked once per thread, while it runs: its name stays when it ends. By slot, forgotten with its thread
        // (ForgetSlot).
        internal static Func<uint, bool?>? StartedByWindows;
        static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (uint Thread, bool ByWindows)> s_startedBy = new System.Collections.Concurrent.ConcurrentDictionary<int, (uint, bool)>();

        static bool? IsPoolThread(int slot, uint thread)
        {
            if (thread == 0 || StartedByWindows is not { } ask)
                return null;
            if (s_startedBy.TryGetValue(slot, out var known) && known.Thread == thread)
                return known.ByWindows;
            bool? answer = ask(thread);
            if (answer is bool byWindows && slot < NoSlot)
                s_startedBy[slot] = (thread, byWindows);
            return answer;
        }

        // The program's functions a thread of the Windows thread pool ran as callbacks, for this session: they tell a thread of
        // the pool that ended before Windows could be asked.
        static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, byte> s_poolCallbacks = new System.Collections.Concurrent.ConcurrentDictionary<ulong, byte>();

        static void LearnPoolCallbacks(IEnumerable<SlotEdge> edges, Func<ulong, FunctionInfo> function)
        {
            foreach (var slot in edges.Where(e => e.Caller == 0).GroupBy(e => e.Slot))
                if (slot.Any(e => function(e.Callee).Os == OsKind.PoolRun) || IsPoolThread(slot.Key, slot.First().ThreadId) == true) // as KindOf: the mark first
                    foreach (var e in slot)
                        if (!s_poolCallbacks.ContainsKey(e.Callee) && function(e.Callee) is { Os: OsKind.None, IsLibrary: false, Kind: CallKind.Normal } f && !IsStartup(f.Display))
                            s_poolCallbacks.TryAdd(e.Callee, 0);
        }

        // A thread of the pool without a mark (only work given by a thread has one, PoolRun: no timer, wait or I/O): Windows
        // started it. Named after its callback, it was a box of its own, one per callback that happened to be a thread's
        // busiest; and Windows ends the pool's threads and starts others as it likes, so the counts in a box stood still.
        // Not known who started it: if it ran nothing but functions known as callbacks.
        static bool RunsPoolCallbacks(List<SlotEdge> running) =>
            IsPoolThread(running[0].Slot, running[0].ThreadId) ?? running.All(e => s_poolCallbacks.ContainsKey(e.Callee));

        // What a thread is named after, of several functions its start calls again and again (a loop in the thread's lambda, the
        // callbacks of code without hooks), once chosen: by the calls below them they overtake each other while it runs, and
        // each time the thread got another name, its tree and counts started again (207 of 400 calls shown). Kept from the
        // function's second call on, until another one is far ahead (FarAhead): two lines logged at the start do not name a
        // thread for good. Per slot (forgotten with its thread, ForgetSlot), by thread and what calls the functions.
        // s_settledFirst: for the other threads of a lambda.
        static readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Collections.Concurrent.ConcurrentDictionary<(uint Thread, ulong Caller), ulong>> s_settled =
            new System.Collections.Concurrent.ConcurrentDictionary<int, System.Collections.Concurrent.ConcurrentDictionary<(uint, ulong), ulong>>();
        static readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, ulong> s_settledFirst = new System.Collections.Concurrent.ConcurrentDictionary<ulong, ulong>();
        const int FarAhead = 10; // times the work of the function the thread is named after
        const int StartCalls = 10; // called fewer times: maybe only at the thread's start
        /// <summary>Slot numbers from here on are not slots: threads that ended, analyzed once (nothing is kept for them).</summary>
        internal const int NoSlot = 1 << 20;

        // pick: the function with the most calls below it now. calls: the pairs of a function that count here, work: its calls and
        // those below them (asked for two or three functions only: a thread can have 200,000 pairs).
        static ulong Settle(int slot, uint thread, ulong caller, bool shared, ulong pick, Func<ulong, IEnumerable<SlotEdge>> calls, Func<ulong, ulong> work)
        {
            ulong Count(ulong f) => calls(f).Aggregate(0ul, (sum, e) => sum + e.Count);
            var key = (thread, caller);
            ulong kept = 0;
            bool own = s_settled.TryGetValue(slot, out var settled) && settled.TryGetValue(key, out kept) && Count(kept) > 0;
            if (own || shared && s_settledFirst.TryGetValue(caller, out kept) && Count(kept) > 0)
            {
                if (kept != pick)
                {
                    // Called once and not back yet: the function the thread runs, after a few others at its start, or after more
                    // of them (it loaded 12 files first) once it has done twice their work.
                    ulong now = work(pick), before = work(kept);
                    bool runs = Count(pick) == 1 && calls(pick).All(IsRunningOnce);
                    if (!(runs && (Count(kept) < StartCalls || now / 2 >= before)) && now / FarAhead < before)
                        pick = kept;
                }
                if (pick != kept && shared)
                    s_settledFirst.TryUpdate(caller, pick, kept); // for the threads after it (also if it had the name from there)
            }
            else if (Count(pick) < 2)
                return pick;
            if (slot < NoSlot)
                s_settled.GetOrAdd(slot, _ => new System.Collections.Concurrent.ConcurrentDictionary<(uint, ulong), ulong>())[key] = pick;
            if (shared)
                s_settledFirst.TryAdd(caller, pick);
            return pick;
        }

        // A function of a DLL that was rebuilt and loaded again: the same one in the build loaded now, once the thread called it.
        static ulong Now(ulong f, IEnumerable<ulong> called, Func<ulong, FunctionInfo> function)
        {
            var old = function(f);
            return !old.Unloaded ? f : called.FirstOrDefault(c => function(c) is { Unloaded: false } now &&
                now.Module == old.Module && now.Lifeline == old.Lifeline && now.Method == old.Method) is ulong found and not 0 ? found : f;
        }

        // A function's work for one that calls it: those calls, and their part of all calls below it (a log function called twice
        // at the thread's start has not the work of its thousands of calls from everywhere else). Calls from below itself are no
        // calls of others: a recursive function's work is all its own.
        static ulong Work(List<SlotEdge> edges, ILookup<ulong, SlotEdge> byCaller, ulong function, IEnumerable<SlotEdge> calls)
        {
            ulong count = calls.Aggregate(0ul, (sum, e) => sum + e.Count), all = 0;
            ulong below = CallsBelow(byCaller, function, out var reached) - 1;
            foreach (var e in edges)
                if (e.Callee == function && !reached.Contains(e.Caller))
                    all += e.Count;
            return count + (all == 0 ? 0 : (ulong)(below * (double)count / all));
        }
        static string PoolKind(ulong lambda, Func<ulong, FunctionInfo> function) => $"library thread ({function(lambda).Display})";

        /// <summary>A thread's kind from its pairs (null: none yet, only start-up code): also from the pairs of its events
        /// when no snapshot had the thread (StoryBuilder).</summary>
        internal static string? KindOf(List<SlotEdge> edges, Func<ulong, FunctionInfo> function) => KindOf(edges, function, out _, out _);

        // poolLambda: the library's lambda that started the thread (0: none), work: the functions it runs (SlotKinds).
        static string? KindOf(List<SlotEdge> edges, Func<ulong, FunctionInfo> function, out ulong poolLambda, out List<ulong> poolWork)
        {
            poolLambda = 0;
            poolWork = new List<ulong>();
            // Once per thread: its pairs by caller (each helper below made the lookup again, or went over all of the
            // thread's pairs per function visited: 0.27 s an update for MariaDB's 65 threads).
            var byCaller = edges.ToLookup(e => e.Caller);
            // The thread's real root is the one with the most calls below it; one-time start-up
            // code (thread_local initializers, CRT helpers) has roots of its own.
            // Not the global objects' constructors and destructors, nor a DllMain, that the loader runs
            // on the main thread before and after main (recorded from the program's start): a DLL
            // whose initializers make more calls than main (which mostly waits) named the main
            // thread after its first initializer, and put main in the DLL's band.
            var roots = edges.Where(e => e.Caller == 0).ToList();
            // A thread of the Windows thread pool (a callback ran there through the runtime's wrapper): one kind, whatever
            // callbacks it ran, each a row. Named after the callback with the most calls below it, the pool's threads were a
            // box per callback that happened to be their busiest, and the other callbacks rows in it (plant: Recorder::compress
            // in WorkerPool::work's box).
            if (roots.Any(e => function(e.Callee).Os == OsKind.PoolRun))
                return OsKinds.WindowsPool;
            // Nor Qt's meta-object lookups: Qt's thread start (its DLL, no hooks) calls metaObject() before run(), and with a
            // call below it (run's calls are all into Qt) it was the root: "FortuneThread::metaObject". Not
            // moc's dispatch (qt_static_metacall, qt_metacall): a queued call's work is below it (the search goes on there).
            var running = roots.Where(e => !IsStartup(function(e.Callee).Display) && !IsMocLookup(function(e.Callee))).ToList();
            // Only start-up code so far (a pool worker's thread_local constructors at its start; the main thread before
            // main): no kind yet, not one named after an initializer (MariaDB: "dynamic initializer for [log0sync.cc]").
            if (running.Count == 0)
                return null;
            // A catch block or another block an exception runs is a part of a function, never what a thread runs (as the only
            // root, all that is known: taken all the same). The same below.
            bool IsBlock(ulong f) => function(f).Kind != CallKind.Normal;
            if (running.Any(e => !IsBlock(e.Callee)))
                running.RemoveAll(e => IsBlock(e.Callee));
            if (RunsPoolCallbacks(running))
                return OsKinds.WindowsPool;
            var root = running.OrderByDescending(e => CallsBelow(byCaller, e.Callee)).ThenByDescending(IsRunningOnce).ThenByDescending(e => e.Count).FirstOrDefault();
            if (root.Callee == 0)
                return null;
            uint thread = root.ThreadId;
            int slot = root.Slot;
            if (running.Count > 1)
            {
                IEnumerable<SlotEdge> Calls(ulong f) => running.Where(e => e.Callee == f);
                ulong settled = Now(Settle(slot, thread, 0, false, root.Callee, Calls, f => Work(edges, byCaller, f, Calls(f))), running.Select(e => e.Callee), function);
                root = running.First(e => e.Callee == settled);
            }
            // The main thread is named after main, whatever start-up code ran on it before (a
            // DLL's start function the C runtime calls from its initializer table, with a plain
            // name and more calls than main: "box (main) of kind InitDriver" in the DLL's band).
            ulong main = roots.Select(r => ProgramMain(byCaller, r.Callee, function)).FirstOrDefault(m => m != 0);
            if (main != 0)
                return function(main).Display;
            // A thread a library started (its lambda at the thread's start, through the standard library's frames only) is
            // named after the library, whatever program code its work reaches: Taskflow's workers run the program's tasks,
            // and each was named after the task it ran first ("main (lambda 2)" next to the pool).
            // Only from a library's root: a function of the program itself that makes a lambda for a thread it starts was
            // "library thread (Program (lambda 1))" (the lambda's own destructor has no source line).
            ulong startLambda = !function(root.Callee).IsLibrary ? root.Callee
                : First(byCaller, root.Callee, f => function(f).IsLambda, f => f != root.Callee && function(f).LibraryName != "std");
            bool libraryStart = function(startLambda).IsLambda && function(startLambda).IsLibrary;
            // Driven by code without hooks (gRPC built without them, in a program with hooks): its hooked roots are library
            // functions that code calls again and again (gRPC's callback runner; the inline std:: helpers the linker took
            // from the program's objects). Not named after the first of them ("library thread (std::basic_string::
            // ~basic_string)"), nor after the program's callback each thread happened to run first (gRPC's callback pool
            // was "ListFeatures", "ListFeatures(bool)", "ListFeatures()"): one kind, its callbacks rows in its box
            // A thread's real start (asio's win_thread_function, std::thread's _Invoke) is one root,
            // called once; a root of the program's own (a Windows thread pool callback) keeps its name, and so does one of
            // moc's dispatch (a Qt worker object's slots, queued: the search goes on to them). Not merely one of several
            // roots (a library's entry next to a one-time helper).
            var rootInfo = function(root.Callee);
            if (!libraryStart && rootInfo.IsLibrary && !rootInfo.IsLambda && !rootInfo.IsQtMoc &&
                (root.Count > 1 || rootInfo.LibraryName == "std" && rootInfo.Display.IndexOf("_Invoke", StringComparison.Ordinal) < 0))
                return "library thread (code without Thread::Insight)";
            ulong entry = libraryStart ? startLambda : FirstOwn(byCaller, root.Callee, function);
            if (entry != root.Callee && !function(entry).IsLibrary)
            {
                IEnumerable<SlotEdge> Calls(ulong f) => edges.Where(e => e.Callee == f && e.Caller != 0 && function(e.Caller).IsLibrary);
                entry = Settle(slot, thread, root.Callee, false, entry, Calls, f => Work(edges, byCaller, f, Calls(f)));
            }
            // Only library code: named after the library's thread function, the lambda it gave
            // std::thread, or rather what that lambda runs (spdlog's queue worker and its periodic
            // flusher were both "library thread (thread::_Invoke)", one box).
            // Only through the standard library's frames from the thread's start (std::thread's _Invoke → invoke → the
            // lambda; through a std::function: → _Func_class::operator() → _Do_call → invoke → the lambda): in an
            // optimized build the thread's lambda is inlined, and the search went on into the work and found a lambda
            // there (Godot's thorvg worker, `[&, i] { run(i); }` inlined: "library thread (_inheritGradient)", from a
            // lambda in the SVG loader below tvg::TaskSchedulerImpl::run; another run, another name).
            if (function(entry).IsLibrary && startLambda is ulong lambda && function(lambda).IsLambda)
            {
                entry = lambda;
                var work = edges.Where(e => e.Caller == lambda && !IsBlock(e.Callee) && function(e.Callee).Os == OsKind.None && !function(e.Callee).IsLambda &&
                        !function(e.Callee).Display.StartsWith("std::", StringComparison.Ordinal)) // not the std::function it calls
                    .OrderByDescending(e => CallsBelow(byCaller, e.Callee)).ThenByDescending(IsRunningOnce).ThenByDescending(e => e.Count).Select(e => e.Callee).Distinct().ToList();
                if (work.Count > 0)
                {
                    IEnumerable<SlotEdge> Calls(ulong f) => byCaller[lambda].Where(e => e.Callee == f);
                    entry = Now(Settle(slot, thread, lambda, true, work[0], Calls, f => Work(edges, byCaller, f, Calls(f))), work, function);
                }
                if (function(lambda).IsLibrary)
                {
                    poolLambda = lambda; // threads it starts that run different functions: one pool (SlotKinds)
                    poolWork = work;
                    if (s_pools.ContainsKey(lambda))
                        return PoolKind(lambda, function); // a pool found before: its name, whatever this one ran
                }
            }
            // A thread lambda is named after the own function it starts that does the work
            // (most calls below it): Server::start's two lambdas become Server::acceptLoop and
            // Server::timerLoop; a Worker::start lambda becomes Fetcher::run, not Log::setThreadName.
            if (function(entry).IsLambda)
            {
                var own = edges.Where(e => e.Caller == entry && !IsBlock(e.Callee) && !function(e.Callee).IsLibrary && !function(e.Callee).IsLambda)
                    .OrderByDescending(e => CallsBelow(byCaller, e.Callee)).ThenByDescending(IsRunningOnce).ThenByDescending(e => e.Count).Select(e => e.Callee).Distinct().ToList();
                // Not when most is done in its own catch blocks: the lambda does the work, not a helper it calls once.
                ulong inBlocks = edges.Where(e => e.Caller == entry && IsBlock(e.Callee)).Select(e => CallsBelow(byCaller, e.Callee)).DefaultIfEmpty().Max();
                ulong pick = own.Count > 0 && CallsBelow(byCaller, own[0]) >= inBlocks ? own[0] : entry;
                ulong itself = entry; // counts as called when its blocks are
                if (own.Count > 0)
                {
                    IEnumerable<SlotEdge> Calls(ulong f) => byCaller[itself].Where(e => f == itself ? IsBlock(e.Callee) : e.Callee == f);
                    entry = Now(Settle(slot, thread, itself, true, pick, Calls, f => f == itself ? inBlocks : Work(edges, byCaller, f, Calls(f))), own, function);
                }
            }
            // A thread that runs only library code (asio's timer thread) says so.
            return function(entry).IsLibrary ? $"library thread ({function(entry).Display})" : function(entry).Display;
        }

        static bool IsMocLookup(FunctionInfo f) =>
            f.IsQtMoc && (f.Method == "metaObject" || f.Method == "qt_metacast");

        // Code the C runtime and the loader run once around a thread's real work (MSVC's names): the
        // constructors and destructors of global objects, a DLL's entry, TLS callbacks.
        // The readable display name has no leading backtick ("dynamic initializer for  [x.cc]"): both forms.
        internal static bool IsStartup(string display)
        {
            display = display.TrimStart('`');
            return IsGlobalObject(display) || display == "DllMain" || display.StartsWith("DllMain ", StringComparison.Ordinal) ||
                display.StartsWith("dynamic TLS", StringComparison.Ordinal);
        }

        /// <summary>The compiler's function that makes or destroys a global object.</summary>
        internal static bool IsGlobalObject(string display)
        {
            display = display.TrimStart('`');
            return display.StartsWith("dynamic initializer for", StringComparison.Ordinal) ||
                display.StartsWith("dynamic atexit destructor for", StringComparison.Ordinal);
        }

        // The program's main function (main, wmain, WinMain, wWinMain): the root itself, or below it
        // through the C runtime's frames (library code, when it is hooked: mainCRTStartup →
        // __scrt_common_main_seh → invoke_main → main); 0 if none. Not below own code, except the root itself: a
        // program's own entry (Godot links with /ENTRY:ShimMainCRTStartup, a .c file that checks the CPU and calls the
        // C runtime's WinMainCRTStartup, not hooked: the main thread was "ShimMainCRTStartup").
        static ulong ProgramMain(ILookup<ulong, SlotEdge> byCaller, ulong start, Func<ulong, FunctionInfo> function)
        {
            var queue = new Queue<(ulong Address, int Depth)>();
            var seen = new HashSet<ulong>();
            queue.Enqueue((start, 0));
            while (queue.Count > 0)
            {
                var (address, depth) = queue.Dequeue();
                if (!seen.Add(address))
                    continue;
                var info = function(address);
                // Not a thread lambda in main; not a function of a namespace that is called main ("worker::main", shown
                // as "main" like every free function: a worker thread whose own root calls it is no main thread).
                // Nor a catch block in main or in a thread lambda of it ("main (lambda 1) (catch)").
                // Nor a method of a class in main ("main::Worker::run").
                if (!info.IsLambda && info.Kind == CallKind.Normal && info.Namespace.Length == 0 && info.Lifeline.StartsWith("[", StringComparison.Ordinal) && IsProgramMain(info.Display))
                    return address;
                if (depth < 4 && (info.IsLibrary || depth == 0 && !info.IsLambda && !IsStartup(info.Display)) && info.Os == OsKind.None)
                    foreach (var e in byCaller[address])
                        queue.Enqueue((e.Callee, depth + 1));
            }
            return 0;
        }

        // "main", also told apart from another function of its name ("main (int, char**)").
        static bool IsProgramMain(string display)
        {
            foreach (var name in new[] { "main", "wmain", "WinMain", "wWinMain" })
                if (display == name || display.StartsWith(name + " ", StringComparison.Ordinal) || display.StartsWith(name + "(", StringComparison.Ordinal))
                    return true;
            return false;
        }

        // Called once and not back yet. Of functions that call nothing (nothing with hooks), the thread is named after such a
        // one, or the one called most: not after a log function it called once at its start.
        static bool IsRunningOnce(SlotEdge e) => e.Count == 1 && e.Ticks == 0;

        // Calls made below a function (all its callees, their callees, ...), plus one for itself.
        static ulong CallsBelow(ILookup<ulong, SlotEdge> byCaller, ulong function) => CallsBelow(byCaller, function, out _);

        static ulong CallsBelow(ILookup<ulong, SlotEdge> byCaller, ulong function, out HashSet<ulong> seen)
        {
            ulong total = 1;
            seen = new HashSet<ulong> { function };
            var stack = new Stack<ulong>();
            stack.Push(function);
            while (stack.Count > 0)
                foreach (var e in byCaller[stack.Pop()])
                {
                    total += e.Count;
                    if (seen.Add(e.Callee))
                        stack.Push(e.Callee);
                }
            return total;
        }

        // The first own function: not a global object's constructor or destructor (the C runtime's start-up code runs those before
        // main, and when main was not recognized the thread was named after the first of them). Nor a catch block
        // (its lambda inlined into the library's frames): what it calls.
        static ulong FirstOwn(ILookup<ulong, SlotEdge> byCaller, ulong start, Func<ulong, FunctionInfo> function) =>
            First(byCaller, start, f => !function(f).IsLibrary && function(f).Kind == CallKind.Normal && !IsStartup(function(f).Display), f => IsStartup(function(f).Display));

        // The first function from start (breadth first, most called first) that `found` takes; start if none.
        static ulong First(ILookup<ulong, SlotEdge> byCaller, ulong start, Func<ulong, bool> found, Func<ulong, bool>? notBelow = null)
        {
            var queue = new Queue<(ulong Address, int Depth)>();
            var seen = new HashSet<ulong>();
            queue.Enqueue((start, 0));
            while (queue.Count > 0)
            {
                var (address, depth) = queue.Dequeue();
                if (!seen.Add(address))
                    continue;
                if (found(address))
                    return address;
                if (depth < 8 && (notBelow == null || !notBelow(address)))
                    foreach (var e in byCaller[address].OrderByDescending(e => e.Count))
                        queue.Enqueue((e.Callee, depth + 1));
            }
            return start;
        }

        public List<FlowView> Analyze(BlockSnapshot snapshot, Dictionary<int, string> slotKinds, Func<ulong, FunctionInfo> function,
            double tscPerSecond, double dt)
        {
            // Slots back after an unavailable read: their calls since the last real read span two
            // updates, but are divided by one (twice the rate). The functions they call are not judged
            // hot this time (once more, and a function called 1,500 times a second was muted for good);
            // the next update judges them again.
            var back = new HashSet<int>(_unavailableBefore.Where(s => !snapshot.UnavailableSlots.Contains(s)));
            _unavailableBefore = new HashSet<int>(snapshot.UnavailableSlots);
            // Slots being taken while they were read (unavailable): as last seen, unchanged (no calls
            // since, not retired, their kind kept). Left out, their calls left the kind's totals for an
            // update and came back at once: a thread's whole count as one update's calls, a function
            // it calls 1,500 times a second taken for hot and muted for good.
            if (snapshot.UnavailableSlots.Count > 0)
            {
                var kinds = new Dictionary<int, string>(slotKinds);
                var cached = new List<SlotEdge>();
                foreach (int slot in snapshot.UnavailableSlots)
                    if (_lastSlotPairs.TryGetValue(slot, out var last))
                    {
                        kinds[slot] = last.Kind;
                        foreach (var p in last.Pairs)
                            cached.Add(new SlotEdge(slot, 0, new RawEdge { Caller = p.Caller, Callee = p.Callee, Count = p.Count, Ticks = p.Ticks }));
                    }
                if (cached.Count > 0)
                {
                    snapshot = snapshot.WithEdges(snapshot.Edges.Concat(cached).ToList());
                    slotKinds = kinds;
                }
            }
            var calls = new Dictionary<(string, ulong), ulong>();
            var inclusive = new Dictionary<(string, ulong), ulong>();
            var children = new Dictionary<(string, ulong), ulong>();
            var lifelines = new Dictionary<string, Dictionary<string, ulong>>();
            var slots = new Dictionary<string, HashSet<int>>();
            var activeSlots = new Dictionary<string, HashSet<int>>();
            var callDelta = new Dictionary<string, ulong>();
            var callGraph = new Dictionary<(string Kind, ulong Caller, ulong Callee), ulong>();
            var pairs = new Dictionary<(string, ulong, ulong), (ulong Count, ulong Ticks)>();
            var slotPairs = new Dictionary<(int, ulong, ulong), (ulong Count, ulong Ticks)>();
            var timerWaits = new Dictionary<(string Kind, ulong Wait), string>(); // OS waits on a waitable timer: its name

            Perf.Count("flows: edges", snapshot.Edges.Count);
            // Per pair of every thread (MariaDB: 420,000 an update): summed by the kind's number, not its name (a name
            // was hashed nine times per pair: 0.6 s an update, more than its events took), the names put back after.
            var kindIds = new Dictionary<string, int>(StringComparer.Ordinal);
            var kindNames = new List<string>();
            var callsById = new Dictionary<(int Kind, ulong Callee), (ulong Count, ulong Ticks)>();
            var pairsById = new Dictionary<(int Kind, ulong Caller, ulong Callee), (ulong Count, ulong Ticks)>();
            var childrenById = new Dictionary<(int Kind, ulong Caller), ulong>();
            using (Perf.Time("flows: edges loop"))
            {
                int lastSlot = int.MinValue, k = -1;
                string? kind = null;
                foreach (var e in snapshot.Edges)
                {
                    if (e.Slot != lastSlot)
                    {
                        lastSlot = e.Slot;
                        if (!slotKinds.TryGetValue(e.Slot, out kind))
                            kind = null;
                        else
                        {
                            if (!kindIds.TryGetValue(kind, out k))
                            {
                                kindIds[kind] = k = kindNames.Count;
                                kindNames.Add(kind);
                            }
                            Add(slots, kind, e.Slot);
                        }
                    }
                    if (kind == null)
                        continue;
                    callsById.TryGetValue((k, e.Callee), out var called);
                    callsById[(k, e.Callee)] = (called.Count + e.Count, called.Ticks + e.Ticks);
                    pairsById.TryGetValue((k, e.Caller, e.Callee), out var pair);
                    pairsById[(k, e.Caller, e.Callee)] = (pair.Count + e.Count, pair.Ticks + e.Ticks);
                    slotPairs.TryGetValue((e.Slot, e.Caller, e.Callee), out var own);
                    slotPairs[(e.Slot, e.Caller, e.Callee)] = (own.Count + e.Count, own.Ticks + e.Ticks);
                    if (e.Caller != 0)
                        Sum(childrenById, (k, e.Caller), e.Ticks);

                    // Activity belongs to this slot, not every slot sharing its kind and callee.
                    // Cached edges of an unavailable slot therefore contribute totals but no activity.
                    var edgeKey = (e.Slot, e.Caller, e.Callee);
                    _previousEdgeCounts.TryGetValue(edgeKey, out ulong countBefore);
                    _previousEdgeCounts[edgeKey] = e.Count;
                    if (e.Count <= countBefore)
                        continue;
                    Add(activeSlots, kind, e.Slot);
                    // A wait on a waitable timer (named when it was set): what wakes the thread is time, not another thread.
                    if (e.LastObject != 0 && TimerName != null && TimerName(e.LastObject) is string timerName && function(e.Callee).Os == OsKind.Wait)
                        timerWaits[(kind, e.Callee)] = timerName;

                    // Only calls made since the last snapshot count as use of the object, so objects that
                    // one thread set up before we attached (or long ago) don't look shared.
                    if (_firstSnapshot || e.LastObject < MinObjectAddress)
                        continue;
                    var callee = function(e.Callee);
                    if (!callee.IsLibrary && callee.IsInstanceMethod &&
                        (_objects.Count < MaxObjects || _objects.ContainsKey((callee.Lifeline, e.LastObject))))
                    {
                        if (!_objects.TryGetValue((callee.Lifeline, e.LastObject), out var kinds))
                            _objects[(callee.Lifeline, e.LastObject)] = kinds = new Dictionary<string, double>();
                        kinds[kind] = snapshot.Time;
                    }
                }
                foreach (var kv in callsById)
                {
                    string name = kindNames[kv.Key.Kind];
                    calls[(name, kv.Key.Callee)] = kv.Value.Count;
                    inclusive[(name, kv.Key.Callee)] = kv.Value.Ticks;
                    var callee = function(kv.Key.Callee);
                    if (callee.IsLibrary)
                        continue;
                    if (!lifelines.TryGetValue(name, out var used))
                        lifelines[name] = used = new Dictionary<string, ulong>();
                    used.TryGetValue(callee.Lifeline, out ulong n);
                    used[callee.Lifeline] = n + kv.Value.Count;
                }
                foreach (var kv in pairsById)
                {
                    string name = kindNames[kv.Key.Kind];
                    callGraph[(name, kv.Key.Caller, kv.Key.Callee)] = kv.Value.Count;
                    pairs[(name, kv.Key.Caller, kv.Key.Callee)] = kv.Value;
                }
                foreach (var kv in childrenById)
                    children[(kindNames[kv.Key.Kind], kv.Key.Caller)] = kv.Value;
            }
            _firstSnapshot = false;
            using var restScope = Perf.Time("flows: after the loop");

            // Calls per function and flow since the last snapshot (rates, active threads).
            var functionDelta = new Dictionary<(string, ulong), ulong>();
            foreach (var kv in calls)
            {
                _previousCalls.TryGetValue(kv.Key, out ulong before);
                ulong delta = kv.Value >= before ? kv.Value - before : 0;
                functionDelta[kv.Key] = delta;
                _previousCalls[kv.Key] = kv.Value;
                if (!function(kv.Key.Item2).IsLibrary)
                    Sum(callDelta, kv.Key.Item1, delta);
            }
            var shared = new Dictionary<string, Dictionary<string, HashSet<string>>>(); // kind -> lifeline -> other kinds
            foreach (var kv in _objects)
            {
                var recent = kv.Value.Where(u => snapshot.Time - u.Value <= RecentSeconds).Select(u => u.Key).ToList();
                if (recent.Count < 2)
                    continue;
                foreach (var kind in recent)
                {
                    if (!shared.TryGetValue(kind, out var byLifeline))
                        shared[kind] = byLifeline = new Dictionary<string, HashSet<string>>();
                    if (!byLifeline.TryGetValue(kv.Key.Lifeline, out var others))
                        byLifeline[kv.Key.Lifeline] = others = new HashSet<string>();
                    foreach (var other in recent)
                        if (other != kind)
                            others.Add(other);
                }
            }

            // Endpoints: classes whose methods do I/O, i.e. a single call that takes long outside the
            // program: in the method itself (a direct OS call such as WinHttpReceiveResponse) or in
            // one library function it calls directly (e.g. opening a file). Many short library calls
            // are CPU work, and waiting in std synchronization is waiting for other threads or time.
            double SelfNsPerCall((string, ulong) key)
            {
                calls.TryGetValue(key, out ulong n);
                inclusive.TryGetValue(key, out ulong incl);
                children.TryGetValue(key, out ulong child);
                return n == 0 || incl <= child ? 0 : (incl - child) / (double)n / tscPerSecond * 1e9;
            }
            var calleesOf = callGraph.Keys.ToLookup(k => (k.Kind, k.Caller), k => k.Callee);
            // By kind, made once: the calls and the call graph of a kind, and per function its callers,
            // the most calling first. Each was looked for in all of the update's pairs again per kind,
            // per I/O function and per callback of a library's loop (an asio thread: hundreds of
            // callbacks, the whole graph grouped and sorted for each; over half of an update's time).
            var callsOfKind = calls.GroupBy(c => c.Key.Item1).ToDictionary(g => g.Key, g => g.ToList());
            var graphOfKind = callGraph.GroupBy(c => c.Key.Kind).ToDictionary(g => g.Key, g => g.ToList());
            var callersOfKind = new Dictionary<string, Dictionary<ulong, List<ulong>>>();
            Dictionary<ulong, List<ulong>> Callers(string kind)
            {
                if (!callersOfKind.TryGetValue(kind, out var callers))
                    callersOfKind[kind] = callers = !graphOfKind.TryGetValue(kind, out var graph) ? new Dictionary<ulong, List<ulong>>()
                        : graph.GroupBy(kv => kv.Key.Callee).ToDictionary(g => g.Key, g => g.OrderByDescending(kv => kv.Value).Select(kv => kv.Key.Caller).ToList());
                return callers;
            }
            _callers.Clear();
            _edges = new HashSet<(string, ulong, ulong)>(callGraph.Keys);
            // Threads gone since the last analysis (no pairs now): theirs go to the ended totals.
            var present = new HashSet<int>(snapshot.Edges.Select(e => e.Slot));
            foreach (int gone in _lastSlotPairs.Keys.Where(k => !present.Contains(k) && !snapshot.UnavailableSlots.Contains(k)).ToList())
                Retire(gone);
            var lastPairs = new Dictionary<int, (string, List<(ulong, ulong, ulong, ulong)>)>();
            foreach (var e in snapshot.Edges)
                if (slotKinds.TryGetValue(e.Slot, out var edgeKind))
                {
                    if (!lastPairs.TryGetValue(e.Slot, out var entry))
                        lastPairs[e.Slot] = entry = (edgeKind, new List<(ulong, ulong, ulong, ulong)>());
                    entry.Item2.Add((e.Caller, e.Callee, e.Count, e.Ticks));
                }
            _lastSlotPairs = lastPairs;
            foreach (var kv in _endedPairs)
            {
                pairs.TryGetValue(kv.Key, out var now);
                pairs[kv.Key] = (now.Count + kv.Value.Count, now.Ticks + kv.Value.Ticks);
            }
            _pairs = pairs;
            _slotPairs = slotPairs;
            foreach (var g in callGraph.Where(kv => kv.Key.Caller != 0).GroupBy(kv => (kv.Key.Kind, kv.Key.Callee)))
                _callers[g.Key] = g.OrderByDescending(kv => kv.Value).First().Key.Caller;
            foreach (var kv in calls.Where(c => c.Value > 0))
            {
                var info = function(kv.Key.Item2);
                if (info.IsLibrary || !info.IsInstanceMethod || _ioFunctions.Contains(kv.Key.Item2))
                    continue;
                // With the OS hooks, time alone only counts in system libraries that do their I/O
                // inside (WinHTTP): a long computation of the program or of std:: code is no I/O.
                bool io = ExactWaits
                    ? calleesOf[kv.Key].Any(c => function(c).IsLibrary && function(c).Os == OsKind.None &&
                        !function(c).Lifeline.StartsWith("std", StringComparison.Ordinal) && !IsStdWait(function(c)) &&
                        SelfNsPerCall((kv.Key.Item1, c)) >= MinIoNs)
                    : SelfNsPerCall(kv.Key) >= MinIoNs || calleesOf[kv.Key].Any(c =>
                        function(c).IsLibrary && !IsStdWait(function(c)) && SelfNsPerCall((kv.Key.Item1, c)) >= MinIoNs);
                if (io)
                    _ioFunctions.Add(kv.Key.Item2);
            }
            // Exact, with the runtime's OS hooks: the own function that reaches an OS I/O call
            // (WriteFile, recv, ...) through library code only, however fast (buffered writes).
            foreach (var key in calls.Keys.Where(k => OsKinds.IsIo(function(k.Item2).Os)).ToList())
            {
                var (owner, _) = OwnCaller(Callers(key.Item1), key.Item2, function);
                if (owner != 0)
                    _ioFunctions.Add(owner);
            }

            var flows = new List<FlowView>();
            foreach (var kind in slots.Keys)
            {
                // Event: most time spent in the function itself, at least MinWaitNs per call.
                ulong wait = 0;
                double waitTicks = 0;
                bool alsoWaitsForWork = OnlyAnswers(kind) == false;
                foreach (var kv in (callsOfKind.TryGetValue(kind, out var ofKind) ? ofKind : new List<KeyValuePair<(string, ulong), ulong>>()).Where(c => c.Value > 0))
                {
                    inclusive.TryGetValue(kv.Key, out ulong incl);
                    children.TryGetValue(kv.Key, out ulong child);
                    double self = incl > child ? incl - child : 0;
                    if (ExactWaits && !OsKinds.IsWait(function(kv.Key.Item2).Os))
                        continue; // long computations are not waits
                    // A thread that waits for work somewhere (pop, accept): that wait, however short.
                    // Waiting for the answer to its own request (recv after send, the event of a job it
                    // pushed), connecting and sleeping are part of the work.
                    bool forWork = alsoWaitsForWork && IsAnswerWait(kind, kv.Key.Item2) == false;
                    if (alsoWaitsForWork && !forWork)
                        continue;
                    if (self > waitTicks && (forWork || self / kv.Value / tscPerSecond * 1e9 >= MinWaitNs))
                    {
                        wait = kv.Key.Item2;
                        waitTicks = self;
                    }
                }
                string? eventText = null;
                double eventRate = 0, waitNs = 0;
                if (wait == 0 && ExactWaits && !_waitOwners.ContainsKey(kind))
                {
                    // Never waits: CPU bound. Its rounds are the calls of the own function its entry
                    // calls most (PhysicsSimulation::run -> step).
                    var graph = graphOfKind.TryGetValue(kind, out var g) ? g : new List<KeyValuePair<(string Kind, ulong Caller, ulong Callee), ulong>>();
                    ulong entry = graph.Where(kv => function(kv.Key.Callee).Display == kind).Select(kv => kv.Key.Callee).FirstOrDefault();
                    var round = graph.Where(kv => kv.Key.Caller == entry && entry != 0 &&
                            !function(kv.Key.Callee).IsLibrary && kv.Value >= 2)
                        .OrderByDescending(kv => kv.Value).Select(kv => kv.Key.Callee).FirstOrDefault();
                    // Only if it is running now: a thread blocked in one long call (main sleeping
                    // until the end) has no time in that call yet, but is not busy.
                    if (round != 0 && functionDelta.TryGetValue((kind, round), out ulong running) && running > 0)
                    {
                        _cycleOwners[kind] = round;
                        eventText = $"busy, never waits: rounds of {function(round).Display}";
                    }
                }
                if (wait != 0)
                {
                    var info = function(wait);
                    eventText = info.Display;
                    if (!info.IsLibrary)
                        _waitOwners[kind] = wait;
                    if (info.IsLibrary)
                    {
                        // A library wait (sleep_for, condition_variable::wait_until): name the own
                        // function that waits, going up through library callers.
                        var (owner, below) = OwnCaller(Callers(kind), wait, function);
                        if (owner != 0)
                        {
                            eventText = $"{function(owner).Display} → {FunctionInfo.WithoutTemplateArguments(info.Method)}";
                            // The story splits a thread's time at the wait owner's calls. When the
                            // own function is the thread's loop itself (entered once per thread, it
                            // never returns), split at the library call it makes to wait (e.g.
                            // wait_for, which calls wait_until): its siblings are the loop's work.
                            // When that library call does not return either (io_context::run: the loop
                            // is in the library, the program's code runs as callbacks from it), split at
                            // the wait call itself.
                            calls.TryGetValue((kind, owner), out ulong ownerCalls);
                            calls.TryGetValue((kind, below), out ulong belowCalls);
                            ulong once = (ulong)slots[kind].Count;
                            _waitOwners[kind] = ownerCalls > once ? owner : belowCalls > once ? below : wait;
                        }
                    }
                    if (timerWaits.TryGetValue((kind, wait), out var timer))
                        eventText += $" ({timer})";
                    waitNs = waitTicks / calls[(kind, wait)] / tscPerSecond * 1e9;
                    _eventRate.TryGetValue(kind, out double r);
                    eventRate = _eventRate[kind] = dt > 0 ? r * 0.4 + functionDelta[(kind, wait)] / dt * 0.6 : r;
                }
                _callRate.TryGetValue(kind, out double cr);
                callDelta.TryGetValue(kind, out ulong cd);
                double callRate = _callRate[kind] = dt > 0 ? cr * 0.4 + cd / dt * 0.6 : cr;

                var processing = lifelines.TryGetValue(kind, out var used)
                    ? used.OrderByDescending(kv => kv.Value).Select(kv => (kv.Key, kv.Value)).ToList()
                    : new List<(string, ulong)>();
                var sharedWith = shared.TryGetValue(kind, out var s)
                    ? s.OrderBy(kv => kv.Key).Select(kv => (kv.Key, (IReadOnlyList<string>)kv.Value.OrderBy(k => k).ToList())).ToList()
                    : new List<(string, IReadOnlyList<string>)>();
                activeSlots.TryGetValue(kind, out var active);
                // Threads that only ran one-time start-up code (e.g. a thread_local initializer on a
                // thread pool thread of the OS) are not flows of the program.
                ulong ownCalls = (ulong)processing.Sum(p => (decimal)p.Item2);
                if (eventText == null && ownCalls <= 2 * (ulong)slots[kind].Count)
                    continue;
                flows.Add(new FlowView(kind, slots[kind].Count, active?.Count ?? 0, eventText, eventRate, waitNs, callRate, processing, sharedWith));
            }
            MaxWaitDepth = _waitOwners.Concat(_cycleOwners).Select(w => WaitDepth(Callers(w.Key), w.Value)).DefaultIfEmpty(0).Max();
            // Threads waiting inside a library loop (io_context::run): their work is the program's
            // functions the library calls back, often many library levels below. Recording has to
            // reach them: the depth of the deepest such callback (library caller, own callee).
            foreach (var w in _waitOwners.Where(w => function(w.Value).IsLibrary))
                foreach (var key in (graphOfKind.TryGetValue(w.Key, out var ofKind) ? ofKind.Select(kv => kv.Key) : Enumerable.Empty<(string Kind, ulong Caller, ulong Callee)>())
                    .Where(k => k.Caller != 0 && function(k.Caller).IsLibrary && !function(k.Callee).IsLibrary && function(k.Callee).Os == OsKind.None))
                    MaxWaitDepth = Math.Max(MaxWaitDepth, Math.Min(WaitDepth(Callers(w.Key), key.Callee), 40));
            // Hot: so many calls that recording their events would overflow the rings.
            var keep = new HashSet<ulong>(_waitOwners.Values.Concat(_cycleOwners.Values));
            var notJudged = new HashSet<(string, ulong)>(snapshot.Edges.Where(e => back.Contains(e.Slot) && slotKinds.ContainsKey(e.Slot))
                .Select(e => (slotKinds[e.Slot], e.Callee)));
            // Not a function that makes OS calls (as the early muting and the candidates): a thread
            // function entered by 1,200 threads in an update (manythreads: Connection::serve) was
            // muted for it, its threads' waits without their caller, one of them a box of its own.
            // A muted signal does not count as one: a loop of notify_one kept its function's events, two for each call.
            var signals = new HashSet<ulong>(IsSignal == null || dt <= 0 ? Enumerable.Empty<ulong>() : functionDelta
                .Where(kv => function(kv.Key.Item2).Os == OsKind.Signal && IsSignal(kv.Key.Item2))
                .GroupBy(kv => kv.Key.Item2).Where(g => IsMuted?.Invoke(g.Key) == true || g.Sum(kv => (double)kv.Value) / dt > HotSignalsPerSecond)
                .Select(g => g.Key));
            var callsOs = new HashSet<ulong>(snapshot.Edges.Where(e => e.Caller != 0 && function(e.Callee).Os != OsKind.None && !signals.Contains(e.Callee)).Select(e => e.Caller));
            HotFunctions = dt <= 0 ? Array.Empty<ulong>() : functionDelta
                .Where(kv => !notJudged.Contains(kv.Key))
                .Where(kv => kv.Value / dt > HotCallsPerSecond && function(kv.Key.Item2).Os == OsKind.None && !keep.Contains(kv.Key.Item2) && !callsOs.Contains(kv.Key.Item2))
                .Select(kv => kv.Key.Item2).Concat(signals).Distinct().ToList();
            // For losses: the functions the loss muting may mute (it picks among them by the events they write), library
            // and the program's own (MariaDB's Debug build under 50 clients: its own code made 366,000 events a second,
            // the analysis took 140,000; with library functions only, two thirds were dropped, the stacks broken).
            // Not where threads wait or make OS calls.
            MuteCandidates = dt <= 0 ? Array.Empty<(ulong, double)>() : functionDelta
                .Where(kv => !notJudged.Contains(kv.Key))
                .Where(kv => kv.Value > 0 && !keep.Contains(kv.Key.Item2) && !callsOs.Contains(kv.Key.Item2) &&
                    function(kv.Key.Item2).Os == OsKind.None)
                .GroupBy(kv => kv.Key.Item2).Select(g => (g.Key, g.Sum(kv => (double)kv.Value) / dt))
                .OrderBy(x => function(x.Key).IsLibrary ? 0 : 1).ThenByDescending(x => x.Item2).ToList();
            return flows.OrderByDescending(f => f.CallRate).ThenBy(f => f.Key, StringComparer.Ordinal).ToList();
        }

        // The depth of target below the thread root (root = 1) on the most-called way, as the
        // story records it; 0 if the root is not reached.
        // callers: per function of the kind its callers, the most calling first (0: the thread's root).
        static int WaitDepth(Dictionary<ulong, List<ulong>> callers, ulong target)
        {
            var seen = new HashSet<ulong>();
            for (ulong f = target; seen.Add(f) && seen.Count < 64;)
            {
                if (!callers.TryGetValue(f, out var up) || up.Count == 0)
                    return 0;
                if (up[0] == 0)
                    return seen.Count;
                f = up.FirstOrDefault(c => !seen.Contains(c));
                if (f == 0)
                    return 0;
            }
            return 0;
        }

        // Waiting for another thread or for time in the standard library.
        static bool IsStdWait(FunctionInfo f) =>
            f.Os == OsKind.Wait || f.Os == OsKind.Sleep || f.Os == OsKind.Message ||
            f.Lifeline.StartsWith("std::condition_variable", StringComparison.Ordinal) ||
            f.Lifeline.StartsWith("std::_Condition_variable", StringComparison.Ordinal) ||
            f.Lifeline.Contains("this_thread") || f.Lifeline.StartsWith("std::mutex", StringComparison.Ordinal) ||
            f.Lifeline.StartsWith("std::future", StringComparison.Ordinal) || f.Lifeline.Contains("semaphore") ||
            f.Method.StartsWith("sleep", StringComparison.Ordinal) || f.Method.StartsWith("wait", StringComparison.Ordinal);

        // The nearest own function above `start` (most-called callers first), and the library
        // function it calls on the way to `start` (e.g. wait_for above wait_until); (0, 0) if none.
        static (ulong Owner, ulong Below) OwnCaller(Dictionary<ulong, List<ulong>> callers, ulong start, Func<ulong, FunctionInfo> function)
        {
            var queue = new Queue<(ulong Address, int Depth, ulong Below)>();
            var seen = new HashSet<ulong>();
            queue.Enqueue((start, 0, 0));
            while (queue.Count > 0)
            {
                var (address, depth, below) = queue.Dequeue();
                if (!seen.Add(address))
                    continue;
                if (address != start && !function(address).IsLibrary)
                    return (address, below);
                if (depth < 8)
                    foreach (ulong caller in callers.TryGetValue(address, out var up) ? up : new List<ulong>())
                        if (caller != 0)
                            queue.Enqueue((caller, depth + 1, address));
            }
            return (0, 0);
        }

        static void Sum<TKey>(Dictionary<TKey, ulong> d, TKey key, ulong value) where TKey : notnull
        {
            d.TryGetValue(key, out ulong v);
            d[key] = v + value;
        }

        static void Add(Dictionary<string, HashSet<int>> d, string key, int value)
        {
            if (!d.TryGetValue(key, out var set))
                d[key] = set = new HashSet<int>();
            set.Add(value);
        }
    }
}
