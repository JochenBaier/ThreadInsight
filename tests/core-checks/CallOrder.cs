// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// The order of a call's calls on the page (CallTree.InOrder): the order the program made them, also when one function is
// called between the others (a log or a library call after each step: in a large program Disconnect came before Connect).
using ThreadInsight.Core;

static class CallOrder
{
    static RawEvent E(ulong f, int d, ulong t, bool exit = false) => new() { Function = f, Tsc = t, DepthAndKind = (uint)(d * 2 + (exit ? 1 : 0)) };
    static FunctionInfo F(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks", f switch
    {
        1 => "Worker::run", 2 => "Worker::session", 10 => "Worker::readConfig", 20 => "std::vector<int>::push_back",
        30 => "Worker::connect", 40 => "Worker::work", 50 => "Worker::wait", 60 => "Worker::disconnect",
        70 => "Worker::pop", 80 => "Worker::process", 90 => "Worker::log", 91 => "Worker::trace", _ => "Worker::x"
    }, "Worker", f == 20 ? null : Own, true), (_, _) => null);
    // Own functions have their source on this PC (without one they are library code: all rows "Library").
    static readonly string Own = Path.Combine(AppContext.BaseDirectory, "CoreChecks.dll");

    // Worker::session's calls in the tree, for these calls made by it (in one call of it; still in it after the first
    // 'upTo' of them; 0: it returns and is called again). More threads: the same calls, each thread 'lag' calls after the one before it.
    // lost: these calls (from, to) of the first thread are not in its events (events lost: a gap).
    static string Order(ulong[] made, int upTo = -1, int threads = 1, int lag = 0, (int From, int To)? lost = null)
    {
        bool open = upTo >= 0;
        if (open)
            made = made.Take(upTo).ToArray();
        var s = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
        var kinds = new Dictionary<int, string>();
        s.CallerOf = (_, f) => f == 1 ? 0ul : f == 2 ? 1ul : 2ul; // the call graph: whose call one is, after a gap
        var reads = new List<SlotEvents>();
        var generations = new Dictionary<int, uint>();
        for (int thread = 0; thread < threads; thread++)
        {
            var events = new List<RawEvent>();
            ulong t = 1000 + (ulong)(thread * lag * 20); // a call each 20 ticks: its entry and exit
            events.Add(E(1, 1, t++));
            events.Add(E(2, 2, t++));
            int call = 0, gapAt = -1;
            foreach (var f in made)
            {
                if (thread == 0 && lost is var (from, to) && call >= from && call < to)
                {
                    gapAt = events.Count;
                    call++;
                    t += 20;
                    continue;
                }
                call++;
                if (f == 0) // Worker::session returns and is called again
                {
                    events.Add(E(2, 2, t++, true));
                    events.Add(E(2, 2, t++));
                    continue;
                }
                events.Add(E(f, 3, t));
                events.Add(E(f, 3, t + 10, true));
                t += 20;
            }
            if (!open)
                events.Add(E(2, 2, t, true));
            generations[thread] = 1;
            if (gapAt >= 0) // the events before the gap, read before
            {
                s.Process(new[] { new SlotEvents(thread, 123u + (uint)thread, events.Take(gapAt).ToArray(), 0, 1) }, kinds, F, generations: generations);
                events.RemoveRange(0, gapAt);
            }
            reads.Add(new SlotEvents(thread, 123u + (uint)thread, events.ToArray(), gapAt >= 0 ? 2u : 0u, 1));
        }
        s.Process(reads.ToArray(), kinds, F, generations: generations);
        var tree = s.CallTrees(kinds, new(), F, DateTime.UtcNow.ToFileTimeUtc(), 10).Single();
        static CallTreeNode? Find(CallTreeNode n, string f) => n.Function == f ? n : n.Calls.Select(c => Find(c, f)).FirstOrDefault(x => x != null);
        return string.Join(", ", Find(tree.Root, "Worker::session")!.Calls.Select(c => c.Function.Replace("Worker::", "").Replace("std::vector<int>::", "")));
    }

    static void Expect(string what, ulong[] made, string expected, int upTo = -1, int threads = 1, int lag = 0, (int, int)? lost = null)
    {
        string got = Order(made, upTo, threads, lag, lost);
        if (got != expected)
            throw new Exception($"{what}: {got} (expected {expected})");
    }

    static ulong[] Loop(int n, Func<int, ulong[]> body) => Enumerable.Range(0, n).SelectMany(body).ToArray();

    public static void Between()
    {
        const string steps = "readConfig, push_back, connect, work, wait, disconnect";
        Expect("plain", new ulong[] { 10, 30, 40, 50, 60 }, "readConfig, connect, work, wait, disconnect");
        Expect("a library call before the steps", new ulong[] { 10, 20, 20, 20, 30, 40, 50, 60 }, steps);
        Expect("library calls between all steps", new ulong[] { 10, 20, 20, 30, 20, 20, 40, 20, 20, 50, 20, 20, 60 }, steps);
        Expect("library calls between some steps", new ulong[] { 10, 20, 20, 30, 40, 50, 20, 20, 60 }, steps);
        Expect("a library call after each step", new ulong[] { 10, 20, 30, 20, 40, 20, 50, 20, 60, 20 }, steps);
        Expect("two threads, the second starting while the first is at connect", new ulong[] { 10, 20, 30, 20, 40, 20, 60, 20 },
            "readConfig, push_back, connect, work, disconnect", threads: 2, lag: 2);
        // Not made in the first call, before the others in each later one: at its place once that is seen a few times (a row
        // does not move after one call: Again).
        Expect("a call not made in the first call", new ulong[] { 30, 40, 60, 0 }.Concat(Loop(6, _ => new ulong[] { 10, 30, 40, 60, 0 })).ToArray(), "readConfig, connect, work, disconnect");
        Expect("a retry: connect again after work failed", new ulong[] { 10, 30, 40, 0, 40, 10, 30, 40 }, "readConfig, connect, work");
        Expect("an own log between all steps", new ulong[] { 10, 90, 30, 90, 40, 90, 50, 90, 60 }, "readConfig, log, connect, work, wait, disconnect");
        // Two helpers taking turns between the steps: each step once, in its place (wait before work).
        Expect("two own helpers taking turns between the steps", new ulong[] { 10, 91, 30, 90, 40, 91, 50, 90, 60 },
            "readConfig, trace, connect, log, work, wait, disconnect");
        Expect("two own helpers taking turns, the caller called again", Loop(3, i => new ulong[] { 10, 91, 30, 90, 40, 91, 50, 90, 60, 0 }),
            "readConfig, trace, connect, log, work, wait, disconnect");
        Expect("a library call and an own log taking turns", new ulong[] { 10, 20, 30, 90, 40, 20, 50, 90, 60 },
            "readConfig, push_back, connect, log, work, wait, disconnect");
        // The same steps again and again: the rows keep their places with every update (they changed places as the
        // counts of "called next" went in and out of ties).
        var again = Loop(3, i => new ulong[] { 20, 30, 20, 40, 20, 50, 20, 60 });
        for (int upTo = 8; upTo <= again.Length; upTo++)
            Expect($"the steps again, after {upTo} calls", again, "push_back, connect, work, wait, disconnect", upTo);
    }

    // A connect made before the first work (Read came before Connect, a large program): only in the first of many
    // calls of the function that works, with logs between; the calls after it lost; connected again now and then.
    public static void Before()
    {
        var first = new ulong[] { 90, 30, 90, 50, 40, 90, 80, 0 };
        var later = new ulong[] { 40, 90, 80, 0 };
        Expect("connected in the first call only", first.Concat(Loop(30, _ => later)).ToArray(), "connect, log, wait, work, process");
        Expect("connected in the first call only, three threads", first.Concat(Loop(30, _ => later)).ToArray(), "connect, log, wait, work, process", threads: 3, lag: 5);
        Expect("the calls after it lost", new ulong[] { 10, 30, 90, 40, 90, 50 }.Concat(Loop(8, _ => new ulong[] { 90, 40, 90, 50 })).ToArray(),
            "readConfig, connect, log, work, wait", lost: (2, 6));
        Expect("the calls after it lost, in a function called again and again", new ulong[] { 10, 30, 90, 0 }.Concat(Loop(8, _ => new ulong[] { 40, 50, 0 })).ToArray(),
            "readConfig, connect, work, wait", lost: (2, 3));
        Expect("connected again now and then", Loop(100, i => i % 40 == 0 ? new ulong[] { 30, 90, 40, 90, 80, 0 } : new ulong[] { 40, 90, 80, 0 }), "connect, log, work, process");
        // Not a step before the others: a loop's own call made first, later as often as the others.
        var loop = Loop(20, _ => new ulong[] { 70, 80, 90 });
        for (int upTo = 3; upTo <= loop.Length; upTo++)
            Expect($"a plain loop, after {upTo} calls", loop, "pop, process, log", upTo);
    }

    // Connected again: connect stays before the reads after each single call (its row moved behind them at the second connect:
    // one read, two connects). In one call of the function or in one each, with a log or a disconnect between, or several reads.
    public static void Again()
    {
        const ulong connect = 30, read = 40, log = 90, disconnect = 60, next = 0;
        var ways = new (string What, ulong[] Made)[]
        {
            ("a call each", Loop(8, _ => new[] { connect, next, read, next })),
            ("connected in the call that read", new[] { connect, next, read, connect, next, read, connect }),
            ("a log before each", Loop(5, _ => new[] { log, connect, log, read })),
            ("a log before some", new[] { log, connect, log, read, connect, log, read, read, connect }),
            ("a disconnect between", Loop(5, _ => new[] { connect, read, read, disconnect })),
            ("a disconnect between, a call each", Loop(5, _ => new[] { connect, next, read, next, read, next, disconnect, next })),
            ("read many times", Loop(100, i => i % 30 == 0 ? new[] { connect, next, read, next } : new[] { read, next })),
            ("read many times, connected in the call that read last", Loop(100, i => i % 30 == 29 ? new[] { read, connect, next } : i == 0 ? new[] { connect, next, read, next } : new[] { read, next })),
        };
        foreach (var (what, made) in ways)
            for (int upTo = Array.IndexOf(made, read) + 1; upTo <= made.Length; upTo++)
            {
                var rows = Order(made, upTo).Split(", ");
                if (Array.IndexOf(rows, "connect") > Array.IndexOf(rows, "work"))
                    throw new Exception($"{what}, after {upTo} calls: {string.Join(", ", rows)} (expected connect before work)");
            }
    }

    // A function called too often to record (muted before session called it): the runtime's table has a thread's pairs in the
    // order they were made first. Its row was the last one, wherever it is called; the rows below a muted function came by
    // their counts (read before connect), and changed places with them.
    public static void CountedOnly()
    {
        const ulong connect = 30, check = 90, read = 40, close = 60;
        string Rows(bool sessionMuted, ulong[] recorded, bool below, params (ulong, long)[] table)
        {
            var s = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc()) { CallerOf = (_, f) => f == 1 ? 0ul : f == 2 ? 1ul : f == 80 ? check : 2ul };
            s.IsMuted = f => f == check || sessionMuted && f == 2;
            s.PairOf = (_, _, callee) => ((ulong)table.FirstOrDefault(x => x.Item1 == callee).Item2, 0ul);
            s.SetPairCallees(new Dictionary<ulong, List<(ulong, long)>> { [1] = new() { (2, 1) }, [2] = table.ToList(), [check] = new() { (80, 1) } });
            if (table.Any(x => x.Item1 == check))
                s.SetMutedCallees(new Dictionary<ulong, List<ulong>> { [2] = new() { check } });
            var events = new List<RawEvent> { E(1, 1, 1000), E(2, 2, 1001) };
            ulong t = 1002;
            foreach (var f in sessionMuted ? Array.Empty<ulong>() : recorded)
            {
                // Below: what check calls is recorded, its own call is not.
                bool under = below && f == 80;
                events.Add(E(f, under ? 4 : 3, t++));
                events.Add(E(f, under ? 4 : 3, t++, true));
            }
            var kinds = new Dictionary<int, string>();
            s.Process(new[] { new SlotEvents(0, 123, events.ToArray(), 0, 1) }, kinds, F, generations: new Dictionary<int, uint> { [0] = 1 });
            var tree = s.CallTrees(kinds, new(), F, DateTime.UtcNow.ToFileTimeUtc(), 10).Single();
            static CallTreeNode? Find(CallTreeNode n, string f) => n.Function == f ? n : n.Calls.Select(c => Find(c, f)).FirstOrDefault(x => x != null);
            return string.Join(", ", Find(tree.Root, "Worker::session")!.Calls.Select(c => c.Function.Replace("Worker::", "")));
        }
        void Expect(string what, string got, string expected)
        {
            if (got != expected)
                throw new Exception($"{what}: {got} (expected {expected})");
        }
        var steps = new[] { connect, read, close };
        Expect("counted only, between", Rows(false, steps, false, (connect, 1), (check, 90000), (read, 5), (close, 1)), "connect, log, work, disconnect");
        Expect("counted only, first", Rows(false, steps, false, (check, 90000), (connect, 1), (read, 5), (close, 1)), "log, connect, work, disconnect");
        Expect("counted only, last", Rows(false, steps, false, (connect, 1), (read, 5), (close, 1), (check, 90000)), "connect, work, disconnect, log");
        Expect("counted only, what it calls recorded", Rows(false, new[] { connect, read, 80ul, close }, true, (connect, 1), (check, 90000), (read, 5), (close, 1)), "connect, log, work, disconnect");
        // A macro's call at the start, one call of it recorded later.
        Expect("counted only, first, a later call recorded", Rows(false, new[] { connect, read, check, close, check }, false, (check, 90000), (connect, 1), (read, 5), (close, 1)), "log, connect, work, disconnect");
        Expect("below a function counted only", Rows(true, steps, false, (connect, 2), (read, 90000), (close, 1)), "connect, work, disconnect");
        Expect("below a function counted only, one of them too", Rows(true, steps, false, (connect, 2), (read, 1), (check, 90000), (close, 5)), "connect, work, log, disconnect");
        Expect("below a function counted only, other counts", Rows(true, steps, false, (connect, 2), (read, 1), (close, 5)), "connect, work, disconnect");
    }

    // A sleeping thread's tree is not built again because other threads call the functions of its rows from the runtime's table
    // (they are for all threads): it gets their counts. It has to look like one built with the new table, whatever changed.
    public static void KeptTree()
    {
        const ulong session = 2, connect = 30, work = 40, disconnect = 60, process = 80, log = 90;
        var kinds = new Dictionary<int, string>();
        StoryBuilder New()
        {
            var s = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc()) { CallerOf = (_, f) => f == 1 ? 0ul : f is session or process ? 1ul : session };
            s.IsMuted = f => f == session;
            s.PairOf = (_, _, _) => (5ul, 0ul);
            // run calls process, which calls session: its connect recorded. run calls session too: no call of it recorded.
            var events = new List<RawEvent> { E(1, 1, 1000), E(process, 2, 1001), E(session, 3, 1002), E(connect, 4, 1003), E(connect, 4, 1004, true),
                E(session, 3, 1005, true), E(process, 2, 1006, true), E(session, 2, 1007), E(session, 2, 1008, true) };
            s.Process(new[] { new SlotEvents(0, 123, events.ToArray(), 0, 1) }, kinds, F, generations: new Dictionary<int, uint> { [0] = 1 });
            return s;
        }
        static Dictionary<ulong, List<(ulong, long)>> Table((ulong, long)[] ofSession, long below = 7) =>
            new() { [1] = new() { (process, 1), (session, 1) }, [process] = new() { (session, 1) }, [session] = ofSession.ToList(), [work] = new() { (log, below) } };
        static Dictionary<ulong, List<(ulong, long)>> Full(long works, long logs)
        {
            var table = Table(new[] { (work, works), (log, logs) });
            table[work] = Enumerable.Range(1000, 2100).Select(f => ((ulong)f, 3L)).ToList();
            table[log] = Enumerable.Range(4000, 5).Select(f => ((ulong)f, 3L)).ToList();
            return table;
        }
        string Tree(StoryBuilder s, Dictionary<ulong, List<(ulong, long)>> table)
        {
            s.SetPairCallees(table);
            var tree = s.CallTrees(kinds, new(), F, DateTime.UtcNow.ToFileTimeUtc(), 10).Single();
            static string Text(CallTreeNode n) => $"{n.Function.Replace("Worker::", "")} {n.Count}{(n.Unrecorded ? "*" : "")}" + (n.Calls.Count > 0 ? "(" + string.Join(", ", n.Calls.Select(Text)) + ")" : "");
            return Text(tree.Root);
        }
        (ulong, long)[] first = { (connect, 1), (work, 10), (disconnect, 2) };
        foreach (var (what, then, kept) in new[]
        {
            ("nothing changed", Table(first), true),
            ("more calls", Table(new[] { (connect, 1L), (work, 5000L), (disconnect, 3L) }, 90), true),
            ("more calls of the last than of the others", Table(new[] { (connect, 1L), (work, 10L), (disconnect, 70000L) }), true),
            ("a call not recorded of one all recorded before", Table(new[] { (connect, 4L), (work, 10L), (disconnect, 2L) }), false),
            ("a new call", Table(new[] { (connect, 1L), (work, 10L), (disconnect, 2L), (log, 1L) }), false),
            ("one gone", Table(new[] { (connect, 1L), (work, 10L) }), false),
            ("fewer calls", Table(new[] { (connect, 1L), (work, 4L), (disconnect, 2L) }), false),
            ("in another order", Table(new[] { (work, 10L), (connect, 1L), (disconnect, 2L) }), false),
            ("full, more calls", Full(5000, 40), true),
            ("full, the other most called", Full(50, 6000), false),
        })
        {
            // More rows than there may be: the most called of session's calls gets them, the other one's calls are cut off.
            bool full = what.StartsWith("full");
            var s = New();
            string before = Tree(s, full ? Full(50, 40) : Table(first));
            if (full && !(before.Contains("work 50*(") && before.Contains("log 40*)")))
                throw new Exception("not cut off at the most rows: " + before.Substring(Math.Max(0, before.Length - 200)));
            if (!full)
            if (!before.Contains("work 10*(log 7*)") || before.Contains("connect 1*"))
                throw new Exception("the rows from the table: " + before);
            string got = Tree(s, then);
            // A new builder has not seen the first table (the order the calls were first seen in): it is given both.
            var fresh = New();
            fresh.IsMuted = _ => false;
            Tree(fresh, full ? Full(50, 40) : Table(first));
            fresh.IsMuted = f => f == session; // built again for it
            string expected = Tree(fresh, then);
            if (fresh.TreesReused != 0)
                throw new Exception(what + ": the tree to compare with was not built");
            if (got != expected)
                throw new Exception($"{what}: {got} (expected {expected})");
            if (s.TreesReused != (kept ? 1 : 0))
                throw new Exception($"{what}: {(kept ? "built again" : "kept")}");
        }
    }

    // session calls log (muted, not recorded), log calls work; work's most frequent caller is process, which session does not
    // call. work belongs below log, not right below session (a row one level too high, next to the right one).
    public static void MutedBetween()
    {
        const ulong session = 2, connect = 30, log = 90, trace = 91, work = 40, process = 80;
        var s = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
        s.CallerOf = (_, f) => f switch { 1 => 0ul, 2 => 1ul, work => process, _ => session };
        s.KnownCall = (_, _, _) => false; // the call graph is worked out less often than the events are read
        s.IsMuted = f => f == log || f == trace;
        s.SetPairCallees(new Dictionary<ulong, List<(ulong, long)>>
        {
            [1] = new() { (session, 1) }, [session] = new() { (connect, 1), (log, 90000), (trace, 90000) }, [log] = new() { (work, 3), (20, 5) },
            [trace] = new() { (log, 90000) }, [process] = new() { (work, 5000) },
        });
        var events = new List<RawEvent> { E(1, 1, 1000), E(session, 2, 1001) };
        ulong t = 1002;
        void Call(ulong f, int depth) { events.Add(E(f, depth, t++)); events.Add(E(f, depth, t++, true)); }
        Call(connect, 3);
        for (int i = 0; i < 3; i++)
            Call(work, 4); // session > log > work
        Call(work, 5);     // session > trace > log > work
        var kinds = new Dictionary<int, string>();
        s.Process(new[] { new SlotEvents(0, 123, events.ToArray(), 0, 1) }, kinds, F, generations: new Dictionary<int, uint> { [0] = 1 });
        var tree = s.CallTrees(kinds, new(), F, DateTime.UtcNow.ToFileTimeUtc(), 10).Single();
        static string Text(CallTreeNode n) => n.Function.Replace("Worker::", "") + (n.Calls.Any(c => !c.Unrecorded) ? "(" + string.Join(" ", n.Calls.Where(c => !c.Unrecorded).Select(Text)) + ")" : "");
        string got = Text(tree.Root);
        if (got != "run(session(connect log(work) trace(log(work))))")
            throw new Exception(got);
    }

    // One call of Worker::session making 5,010 different calls (more than a node may have): the last 10 have no row. They are
    // not calls of session: it was called once, and its time is its own call's (it showed 11 calls and a tenth of its time).
    // The tree says how many calls have no row.
    public static void FullTree()
    {
        var s = new StoryBuilder(1000, 1, (ulong)DateTime.UtcNow.ToFileTimeUtc());
        var events = new List<RawEvent> { E(1, 1, 1000), E(2, 2, 1001) };
        ulong t = 1002;
        for (ulong f = 0; f < 5010; f++)
        {
            events.Add(E(100 + f, 3, t));
            events.Add(E(100 + f, 3, t + 1, true));
            t += 2;
        }
        events.Add(E(2, 2, t, true));
        s.Process(new[] { new SlotEvents(0, 123, events.ToArray(), 0, 1) }, new Dictionary<int, string>(), F, generations: new Dictionary<int, uint> { [0] = 1 });
        var tree = s.CallTrees(new Dictionary<int, string>(), new(), F, DateTime.UtcNow.ToFileTimeUtc(), 10).Single();
        static CallTreeNode? Find(CallTreeNode n, string f) => n.Function == f ? n : n.Calls.Select(c => Find(c, f)).FirstOrDefault(x => x != null);
        var session = Find(tree.Root, "Worker::session")!;
        double ms = (t - 1001) / 1000.0 * 1000; // its one call, at 1000 ticks a second
        if (session.Count != 1 || Math.Abs(session.AverageMs - ms) > 0.5 || tree.NotShown != 10)
            throw new Exception($"session x{session.Count}, avg {session.AverageMs:0.0} ms (expected x1, {ms:0.0} ms); {tree.NotShown} calls without a row (expected 10)");
    }

    public static void Loops()
    {
        Expect("a log made once in a loop", Loop(20, i => i == 5 ? new ulong[] { 70, 90, 80 } : new ulong[] { 70, 80 }), "pop, log, process");
        Expect("two calls made once each, at the same place", Loop(20, i => i == 5 ? new ulong[] { 70, 90, 80 } : i == 9 ? new ulong[] { 70, 91, 80 } : new ulong[] { 70, 80 }), "pop, log, trace, process");
        Expect("a log made at the end once", Loop(20, i => i == 5 ? new ulong[] { 70, 80, 90 } : new ulong[] { 70, 80 }), "pop, process, log");
        // Between two calls of the same library function, a call made once is after the loop's calls made first: which
        // of them it came between is not known (the old order had it at its place, by its count).
        Expect("a library call between, a log once", Loop(10, i => i == 4 ? new ulong[] { 70, 20, 90, 20, 80, 20 } : new ulong[] { 70, 20, 80, 20 }), "pop, push_back, process, log");
        Expect("two calls made sometimes, one after the other", Loop(12, i => i % 4 == 2 ? new ulong[] { 70, 40, 50, 80 } : new ulong[] { 70, 80 }), "pop, work, wait, process");
        Expect("batches (the first one empty), then a call after the loop",
            new ulong[] { 70, 80 }.Concat(Loop(5, i => new ulong[] { 70, 40, 50, 40, 50, 80 })).Concat(new ulong[] { 60 }).ToArray(),
            "pop, work, wait, process, disconnect");
        // An init before a queue's loop; the lock (connect) taken without waiting the first time is not recorded then.
        Expect("an init, then a lock recorded only when it waits", new ulong[] { 10, 20, 50, 30, 20, 40, 0 }.Concat(Loop(6, _ => new ulong[] { 10, 30, 20, 40, 0 })).ToArray(),
            "readConfig, connect, push_back, wait, work");
        var withLog = Loop(6, i => new ulong[] { 70, 90, 40, 90, 80, 40, 80, 90 });
        for (int upTo = 8; upTo <= withLog.Length; upTo++)
            Expect($"an own log called three times a round, after {upTo} calls", withLog, "pop, log, work, process", upTo);
        Expect("one of two calls before the same call, then a call after the loop", new ulong[] { 70, 90, 80, 70, 91, 80 }.Concat(Loop(5, _ => new ulong[] { 70, 80 })).Append(60ul).ToArray(), "pop, log, trace, process, disconnect");
        var everyOther = Loop(12, i => i % 2 == 1 ? new ulong[] { 70, 90, 80 } : new ulong[] { 70, 80 });
        // The first calls are the same as a connect made again after a read (Again): the log as it was made first until process
        // was made more often than a few times (6), then at its place; its row moves this once.
        int sixth = Enumerable.Range(0, everyOther.Length).Where(i => everyOther[i] == 80).ElementAt(5) + 1;
        for (int upTo = 5; upTo <= everyOther.Length; upTo++)
            Expect($"a log every other round, after {upTo} calls", everyOther, upTo < sixth ? "pop, process, log" : "pop, log, process", upTo);
    }
}
