// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// Who waits for whom (src/ThreadInsight.Core/WaitGraph.cs): deadlocks that are some, and those that only look like one.
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using ThreadInsight.Core;

static class WaitGraph
{
    const ulong Set = 10, Wait = 20, Lock = 40, Release = 50;
    const ulong Second = 1_000_000; // ticks

    static readonly string Source = Environment.ProcessPath!; // any file that exists
    static FunctionInfo F(ulong f) => f switch
    {
        Set => FunctionInfo.ForOs("SetEvent", OsKind.Signal),
        Wait => FunctionInfo.ForOs("WaitForSingleObject", OsKind.Wait),
        Lock => FunctionInfo.ForOs("AcquireSRWLockExclusive", OsKind.Lock),
        Release => FunctionInfo.ForOs("ReleaseMutex", OsKind.Signal),
        _ => FunctionInfo.From(new FunctionSymbol(f, "checks", $"Worker{f}::run", $"Worker{f}", Source, true), (_, _) => null), // (own code: its source is here)
    };
    static RawEvent E(ulong t, ulong f, ulong o, int d, bool exit = false) => new() { Tsc = t, Function = f, Object = o, DepthAndKind = ((ulong)d << 1) | (exit ? 1UL : 0) };
    static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    // A program of threads given by their entry functions (two of one function: one kind): slot i is thread 100 + i.
    sealed class Program
    {
        readonly StoryBuilder _story = new(Second, 1, (ulong)DateTime.Now.ToFileTimeUtc());
        readonly Dictionary<int, string> _kinds;
        readonly Dictionary<int, uint> _ids;
        readonly List<RawEvent>[] _events;
        public Dictionary<ulong, uint> Owners = new();

        public Program(params ulong[] entries)
        {
            _kinds = entries.Select((e, i) => (e, i)).ToDictionary(x => x.i, x => $"Worker{x.e}::run");
            _ids = entries.Select((_, i) => i).ToDictionary(i => i, i => (uint)(100 + i));
            _events = entries.Select(e => new List<RawEvent> { E(1, e, 0, 1) }).ToArray();
        }

        public void Enter(int slot, ulong t, ulong function, ulong on, int depth = 2) => _events[slot].Add(E(t, function, on, depth));
        public void Exit(int slot, ulong t, ulong function, ulong on, int depth = 2) => _events[slot].Add(E(t, function, on, depth, true));
        public void Signal(int slot, ulong t, ulong on, int depth = 2) { Enter(slot, t, Set, on, depth); Exit(slot, t + 1, Set, on, depth); }
        // A wait for a mutex that got it (signalled), and its release.
        public void Take(int slot, ulong t, ulong mutex) { Enter(slot, t, Wait, mutex); var e = E(t + 1, Wait, mutex, 2, true); e.DepthAndKind |= (ulong)WaitEnd.Signalled << 48; _events[slot].Add(e); }
        // The end of the slot's index-th event (an exit), and an event put before it.
        public void SetEnd(int slot, int index, WaitEnd end) { var e = _events[slot][index + 1]; e.DepthAndKind |= (ulong)end << 48; _events[slot][index + 1] = e; }
        public void Insert(int slot, int index, RawEvent e) => _events[slot].Insert(index + 1, e);
        public void Give(int slot, ulong t, ulong mutex) { Enter(slot, t, Release, mutex); Exit(slot, t + 1, Release, mutex); }
        // Handles the runtime named mutexes (CreateMutex, OpenMutex).
        public void Mutexes(params ulong[] handles) => _story.SetHandles(handles.ToDictionary(h => h, h => new OsHandle(h, HandleKind.Mutex, false, 0, "mutex")));
        public void NamedMutexes(params (ulong Handle, string Name)[] handles) =>
            _story.SetHandles(handles.ToDictionary(h => h.Handle, h => new OsHandle(h.Handle, HandleKind.Mutex, false, 0, "mutex " + h.Name)));

        // A page of a moment; the owners are read right after it (later: so long after). completeTo: all rings are read up to
        // there (the page's moment), or a ring that can't be read is left out of that: allReadTo.
        public DateTime StateTime => _story.StateTime;

        public Dictionary<uint, ThreadCallTree> Page(ulong now, ulong later = 10, ulong? completeTo = null, ulong allReadTo = 0)
        {
            _story.Process(_events.Select((e, i) => new SlotEvents(i, (uint)(100 + i), e.ToArray(), 0, 1)).ToArray(), _kinds, F, generations: _kinds.ToDictionary(k => k.Key, _ => 1u),
                completeTo: completeTo ?? now, allReadTo: allReadTo);
            foreach (var e in _events)
                e.Clear();
            _story.SetLockOwners(new LockOwners(new Dictionary<ulong, uint>(Owners), now + later, now + later + 5));
            return _story.CallTrees(_kinds, _ids, F, DateTime.Now.ToFileTimeUtc(), now).SelectMany(t => t.PerThread).ToDictionary(t => t.ThreadId);
        }
    }
    static string Say(Dictionary<uint, ThreadCallTree> page) => string.Join("; ", page.Values.OrderBy(t => t.ThreadId).Take(12).Select(t =>
        $"{t.ThreadId} {(t.Stuck ? "stuck" : t.Overdue ? "overdue" : "-")} '{t.DeadlockText}'"));
    static void Expect(Dictionary<uint, ThreadCallTree> page, params (uint Thread, bool Stuck, string Deadlock)[] expected)
    {
        foreach (var (thread, stuck, deadlock) in expected)
            Require(page[thread].Stuck == stuck && page[thread].DeadlockText == deadlock, $"thread {thread} should be {(stuck ? "stuck" : "not stuck")} '{deadlock}': {Say(page)}");
    }

    // Thread i waits for lock 9000 + i, which the next one has.
    static Program Circle(int threads, ulong start = 20)
    {
        var p = new Program(Enumerable.Range(0, threads).Select(i => (ulong)(1000 + i)).ToArray());
        for (int i = 0; i < threads; i++)
        {
            p.Enter(i, start, Lock, (ulong)(9000 + i));
            p.Owners[(ulong)(9000 + i)] = (uint)(100 + (i + 1) % threads);
        }
        return p;
    }

    // A thread that waits 12 ms when the events are read: the page says 12 ms, however late it is drawn. The moment the trees
    // show (StateTime) is on the events' clock, as the wait's start (WaitingSince); measured to the time the page was drawn,
    // the wait grew by the page's delay.
    public static void WaitTimeOfPage()
    {
        var p = new Program(1000);
        p.Enter(0, Second, Wait, 77);
        var page = p.Page(Second + Second * 12 / 1000);
        Thread.Sleep(300);
        var since = page[100].WaitingSince ?? throw new InvalidOperationException("no wait start");
        double ms = (p.StateTime - since).TotalMilliseconds;
        Require(Math.Abs(ms - 12) < 0.5, $"the wait at the page's moment: {ms:0.0} ms (expected 12 ms)");
    }

    // Win32 mutexes: their owners from the events (a wait that got one, its releases). Two threads hold one each and wait for
    // the other's: a deadlock, proven (all rings read past the moments they got them, no release). One released: none. A handle
    // the runtime did not name a mutex: no owner from a wait on it.
    public static void Mutexes()
    {
        Program TwoMutexes(bool released, bool named)
        {
            var p = new Program(1000, 1001);
            if (named)
                p.Mutexes(7000, 7001);
            p.Take(0, 10, 7000);
            p.Take(1, 20, 7001);
            if (released)
                p.Give(0, 30, 7000);
            p.Enter(0, Second, Wait, 7001);
            p.Enter(1, Second + 5, Wait, 7000);
            return p;
        }
        var page = TwoMutexes(false, true).Page(5 * Second, allReadTo: 5 * Second);
        Expect(page, (100, true, "deadlock"), (101, true, "deadlock"));
        Require(page[100].Chain.Any(c => c.Text.Contains("holds the mutex")), $"the chain names the mutex: {string.Join(" / ", page[100].Chain.Select(c => c.Text))}");
        page = TwoMutexes(true, true).Page(5 * Second, allReadTo: 5 * Second);
        Require(page.Values.All(t => t.DeadlockText == ""), $"one released: {Say(page)}");
        page = TwoMutexes(false, false).Page(5 * Second, allReadTo: 5 * Second);
        Require(page.Values.All(t => t.DeadlockText == ""), $"not named mutexes: {Say(page)}");
        // Not proven while the rings are read only up to before one of them got its mutex.
        page = TwoMutexes(false, true).Page(5 * Second, allReadTo: 15);
        Require(page.Values.All(t => t.DeadlockText != "deadlock"), $"read up to before: {Say(page)}");

        // A wait for all of two mutexes that got them, one abandoned (its owner ended without releasing it): both are its
        // thread's now, as with a wait for all that got them signalled. It holds 7001 and waits for 7002, the other thread holds
        // 7002 and waits for 7001: a deadlock (the runtime said only "abandoned", and only the first mutex was taken: overdue
        // only).
        foreach (var end in new[] { WaitEnd.All, WaitEnd.AllAbandoned })
        {
            var w = new Program(1000, 1001);
            w.Mutexes(7000, 7001, 7002);
            w.Enter(0, 10, Wait, 7000);
            var other = E(10, Wait, 7001, 3, true);
            other.DepthAndKind |= (ulong)WaitEnd.WaitedObject << 48;
            w.Exit(0, 11, Wait, 7000); // (its end set below)
            w.Take(1, 15, 7002);
            w.Enter(0, Second, Wait, 7002);
            w.Enter(1, Second + 5, Wait, 7001);
            w.SetEnd(0, 1, end);
            w.Insert(0, 1, other);
            page = w.Page(5 * Second, allReadTo: 5 * Second);
            Expect(page, (100, true, "deadlock"), (101, true, "deadlock"));
        }

        // Two handles of one named mutex M (CreateMutex and OpenMutex): A (slot 2) takes it through one and releases it through
        // the other, C (slot 0, read first) takes it then and keeps it. B holds Y and waits for M; A waits for Y. C holds M:
        // no deadlock (by handle, A's release was older than C's take and A stayed M's owner).
        var q = new Program(1000, 1001, 1002);
        q.NamedMutexes((7000, "M"), (7002, @"Local\M"), (7001, "Y"));
        q.Take(2, 10, 7000);
        q.Give(2, 20, 7002);
        q.Take(0, 30, 7002);
        q.Take(1, 15, 7001);
        q.Enter(2, Second, Wait, 7001);
        q.Enter(1, Second + 5, Wait, 7000);
        page = q.Page(5 * Second, allReadTo: 5 * Second);
        Require(page.Values.All(t => t.DeadlockText != "deadlock"), $"one named mutex, two handles: {Say(page)}");

        // A holds X and M, C holds Y; A hands M on to B, which gives it back at once. B's ring is read before A's release of M
        // or after it: A still holds X, waits for Y, and C for X: a deadlock (read before, A's release was of a mutex not
        // known as its own, and X was forgotten too). With M taken twice, and with A's take of M read last too.
        foreach (int b in new[] { 0, 1 })
            foreach (int times in new[] { 1, 2 })
                foreach (bool apart in new[] { true, false })
                {
                    int a = 1 - b;
                    var h = new Program(1000, 1001, 1002);
                    h.Mutexes(7000, 7001, 7002);
                    h.Take(a, 10, 7000);
                    h.Take(2, 12, 7001);
                    for (int i = 0; i < times; i++)
                        h.Take(a, 20 + 5 * (ulong)i, 7002);
                    if (apart)
                        h.Page(40, allReadTo: 40);
                    for (int i = 0; i < times; i++)
                        h.Give(a, 90 + 5 * (ulong)i, 7002);
                    h.Take(b, 101, 7002);
                    h.Give(b, 110, 7002);
                    h.Enter(a, Second, Wait, 7001);
                    h.Enter(2, Second + 5, Wait, 7000);
                    page = h.Page(5 * Second, allReadTo: 5 * Second);
                    Require(page[(uint)(100 + a)].DeadlockText == "deadlock" && page[102].DeadlockText == "deadlock",
                        $"handed on, read {(b == 0 ? "before" : "after")} its release, taken {times} times{(apart ? "" : ", in one read")}: {Say(page)}");
                }

        // The same, A's second take of M and its releases read only after B has got M and given it back (A's first take was
        // read in the update before): both of A's takes are over, X stays its own.
        {
            var h = new Program(1000, 1001, 1002);
            h.Mutexes(7000, 7001, 7002);
            h.Take(0, 10, 7000);
            h.Take(2, 12, 7001);
            h.Take(0, 20, 7002);
            h.Take(1, 101, 7002);
            h.Give(1, 110, 7002);
            h.Page(40, allReadTo: 21);
            h.Take(0, 25, 7002);
            h.Give(0, 90, 7002);
            h.Give(0, 95, 7002);
            h.Enter(0, Second, Wait, 7001);
            h.Enter(2, Second + 5, Wait, 7000);
            page = h.Page(5 * Second, allReadTo: 5 * Second);
            Require(page[100].DeadlockText == "deadlock" && page[102].DeadlockText == "deadlock", $"taken twice, the second read after the hand-over: {Say(page)}");
        }

        // Two mutexes whose names the runtime cut to the same 100 characters: other mutexes. C (slot 0) holds X, A (slot 2)
        // takes Z; B holds Y and waits for X, A waits for Y: A does not hold X, no deadlock.
        string cut = new string('n', 100);
        var r = new Program(1000, 1001, 1002);
        r.NamedMutexes((7000, cut), (7002, cut), (7001, "Y"));
        r.Take(0, 10, 7000);
        r.Take(2, 20, 7002);
        r.Take(1, 15, 7001);
        r.Enter(2, Second, Wait, 7001);
        r.Enter(1, Second + 5, Wait, 7000);
        page = r.Page(5 * Second, allReadTo: 5 * Second);
        Require(page.Values.All(t => t.DeadlockText != "deadlock"), $"names cut alike: {Say(page)}");
    }

    public static void Circles()
    {
        foreach (int threads in new[] { 1, 2, 8, 9, 16, 1000 })
        {
            var p = Circle(threads);
            var first = p.Page(5 * Second);
            // One thread alone: its lock's owner may be itself because it just got it; nothing is said before it is proven.
            string probably = threads == 1 ? "" : "probably deadlocked";
            Require(first.Values.All(t => t.DeadlockText == probably), $"{threads} threads, first page: {Say(first)}");
            var page = p.Page(6 * Second);
            Require(page.Count == threads && page.Values.All(t => t.Stuck && t.DeadlockText == "deadlock"), $"{threads} threads: {Say(page)}");
            var chain = page[100].Chain;
            Require(chain.Count <= 9 && chain[^1].Text.Contains("back to the start") && chain[^1].Text.EndsWith("deadlock"), $"{threads} threads, the chain ends with '{chain[^1].Text}'");
            if (threads == 16)
                Require(chain[^1].Text.Contains("7 more"), $"16 threads, the chain ends with '{chain[^1].Text}'");
        }
    }

    // Two in a deadlock, a third waits for the first of them, a fourth for the third, a fifth for a thread that computes.
    public static void Blocked()
    {
        var p = new Program(1000, 1001, 1002, 1003, 1004, 1005);
        foreach (var (slot, owner) in new[] { (0, 101u), (1, 100u), (2, 100u), (3, 102u), (4, 105u) })
        {
            p.Enter(slot, 20, Lock, (ulong)(9000 + slot));
            p.Owners[(ulong)(9000 + slot)] = owner;
        }
        p.Page(5 * Second);
        var page = p.Page(6 * Second);
        Expect(page, (100, true, "deadlock"), (101, true, "deadlock"), (102, true, "blocked by a deadlock"), (103, true, "blocked by a deadlock"), (104, false, ""), (105, false, ""));
        Require(page[104].Overdue, "a long wait for a lock is longer than usual");
        Require(page[103].Chain[^1].Text.Contains("(again): deadlock this thread is not in"), $"the blocked thread's chain ends with '{page[103].Chain[^1].Text}'");
    }

    // Proven: the owner read in both waits, which go on after it. However short the waits are.
    public static void Proof()
    {
        var p = Circle(2, start: Second);
        Expect(p.Page(Second + Second / 10), (100, false, ""), (101, false, ""));
        Expect(p.Page(Second + 3 * Second / 10), (100, true, "deadlock"), (101, true, "deadlock"));

        // The viewer is behind: its pages are of moments before the owners' read. The owners are today's, the waits are not.
        p = Circle(2);
        Expect(p.Page(5 * Second, later: 60 * Second), (100, true, "probably deadlocked"), (101, true, "probably deadlocked"));
        Expect(p.Page(6 * Second, later: 60 * Second), (100, true, "probably deadlocked"), (101, true, "probably deadlocked"));
        Expect(p.Page(64 * Second, later: 60 * Second), (100, true, "probably deadlocked"), (101, true, "probably deadlocked"));
        Expect(p.Page(66 * Second, later: 60 * Second), (100, true, "deadlock"), (101, true, "deadlock")); // it has come to the first read

        // Another owner at each page: none of them proven.
        p = Circle(2);
        p.Page(5 * Second);
        p.Owners[9000] = 100; // 100 got its own lock meanwhile (its exit is not read yet)
        Expect(p.Page(6 * Second), (100, false, ""), (101, false, ""));

        // 101 began to wait after the first owner of 9000 was read: it may have released the lock before that.
        p = new Program(1000, 1001);
        p.Owners[9000] = 101; p.Owners[9001] = 100;
        p.Enter(0, Second, Lock, 9000);
        p.Page(2 * Second);
        p.Enter(1, 2 * Second + 1000, Lock, 9001);
        Expect(p.Page(2 * Second + Second / 2), (100, false, ""), (101, false, ""));
        Expect(p.Page(3 * Second), (100, true, "deadlock"), (101, true, "deadlock"));

        // The same with a viewer behind: both owners were read in a wait that went on, but 9000's before 101 began to wait.
        p = new Program(1000, 1001);
        p.Owners[9000] = 101; p.Owners[9001] = 100;
        const ulong Part = Second / 100;
        p.Enter(0, Second, Lock, 9000);
        p.Page(200 * Part, later: 345 * Part);      // 9000's owner read at 5.45 s
        p.Enter(1, 550 * Part, Lock, 9001);
        p.Page(552 * Part, later: 100 * Part);      // 9001's at 6.52 s
        Expect(p.Page(700 * Part), (100, false, ""), (101, false, ""));
        Expect(p.Page(720 * Part), (100, true, "deadlock"), (101, true, "deadlock"));
    }

    // A thread's exit from its wait is in a ring that was not read yet: not behind at the page before, and later than the
    // owner's read, but that says nothing about this ring ("deadlock" for one page).
    public static void NotReadYet()
    {
        foreach (bool left in new[] { false, true }) // left: a ring that can't be read, the others are complete without it
        {
            Dictionary<uint, ThreadCallTree> Behind(Program p, ulong now, ulong read) => left ? p.Page(now, allReadTo: read) : p.Page(now, completeTo: read);
            // One thread: it got the lock, the owner read is itself.
            var p = new Program(1000);
            p.Enter(0, Second, Lock, 9000);
            p.Owners[9000] = 100;
            Expect(p.Page(Second + 10), (100, false, ""));
            Expect(Behind(p, 2 * Second, Second + 15), (100, false, ""));
            Expect(Behind(p, 3 * Second, Second + 15), (100, false, ""));
            p.Exit(0, Second + 12, Lock, 9000);
            Expect(p.Page(4 * Second), (100, false, ""));

            // Two: 101 got its lock 9001 and left it, 100 took that and waits for 101, which runs.
            p = new Program(1000, 1001);
            p.Enter(1, Second, Lock, 9001);
            p.Enter(0, Second + 5, Lock, 9000);
            p.Owners[9000] = 101; p.Owners[9001] = 100;
            p.Page(Second + 10);
            var page = Behind(p, Second + Second / 2, Second + 15);
            Require(page.Values.All(t => t.DeadlockText != "deadlock"), $"two threads: {Say(page)}");
            p.Exit(1, Second + 2, Lock, 9001);
            Expect(p.Page(2 * Second), (100, false, ""), (101, false, ""));

            // A real one is still said, once all rings are read that far.
            p = Circle(2);
            p.Page(5 * Second);
            Require(Behind(p, 6 * Second, 5 * Second).Values.All(t => t.DeadlockText == "probably deadlocked"), "proven too early");
            Require(p.Page(7 * Second).Values.All(t => t.DeadlockText == "deadlock"), "not proven though all is read");
            // ... and stays one while the viewer is behind again.
            Require(Behind(p, 8 * Second, 7 * Second).Values.All(t => t.DeadlockText == "deadlock"), "a proven one is taken back");
        }
    }

    // A client asks, then waits for the answer, both in one function (a request); a worker waits for the question, then answers.
    static void Ask(Program p, int client, int worker, ulong t, ulong question, ulong answer, bool answered = true)
    {
        p.Enter(worker, t, Wait, question);
        p.Enter(client, t + 5, 150, 0);
        p.Signal(client, t + 10, question, 3);
        p.Exit(worker, t + 20, Wait, question);
        p.Enter(client, t + 25, Wait, answer, 3);
        if (!answered)
            return;
        p.Signal(worker, t + 40, answer);
        p.Exit(client, t + 50, Wait, answer, 3);
        p.Exit(client, t + 51, 150, 0);
    }

    public static void Answer()
    {
        // The worker forgets the answer: both wait for each other, as far as their usual wakers tell.
        var p = new Program(100, 200);
        ulong t = 100;
        for (int i = 0; i < 40; i++, t += 100)
            Ask(p, 0, 1, t, 6, 5);
        Ask(p, 0, 1, t, 6, 5, answered: false);
        p.Enter(1, t + 30, Wait, 6);
        p.Page(5 * Second);
        Expect(p.Page(6 * Second), (100, true, "probably deadlocked"), (101, true, "probably deadlocked"));
    }

    // Not a deadlock: one worker of the pool is idle, the other computes the answer.
    public static void Pool()
    {
        var p = new Program(100, 200, 200);
        ulong t = 100;
        for (int i = 0; i < 40; i++, t += 100)
            Ask(p, 0, 1 + i % 2, t, 6 + (ulong)(i % 2), 5);
        p.Enter(1, t, Wait, 6);
        Ask(p, 0, 2, t, 7, 5, answered: false);
        p.Enter(2, t + 30, 250, 0); // computes
        p.Page(5 * Second);
        var page = p.Page(6 * Second);
        // (The idle one is stuck as its client is: a thread that waits for a stuck one.)
        Expect(page, (100, true, ""), (101, true, ""), (102, false, ""));
        Require(page[100].Chain.Single().Text.Contains("one of its 2 threads") && page[100].Chain[0].Text.Contains("1 wait now, 1 run"), $"the chain says '{page[100].Chain[0].Text}'");
    }

    // The usual waker: by kind, whatever the places it signals from; none if another kind does it too.
    public static void Wakers()
    {
        foreach (var (others, expected) in new[] { (6, "probably deadlocked"), (30, "") })
        {
            // 60 answers of 101 from 12 places, 5 from each, and some of 102 from one place.
            var p = new Program(100, 200, 300);
            ulong t = 100;
            for (int i = 0; i < 60; i++, t += 100)
            {
                p.Enter(1, t, Wait, 6); p.Enter(0, t + 5, 150, 0); p.Signal(0, t + 10, 6, 3); p.Exit(1, t + 20, Wait, 6);
                p.Enter(0, t + 25, Wait, 5, 3);
                ulong place = 500 + (ulong)(i % 12);
                p.Enter(1, t + 30, place, 0); p.Signal(1, t + 40, 5, 3); p.Exit(1, t + 45, place, 0);
                p.Exit(0, t + 50, Wait, 5, 3); p.Exit(0, t + 51, 150, 0);
            }
            for (int i = 0; i < others; i++, t += 100)
            {
                p.Enter(0, t, 150, 0); p.Signal(0, t + 1, 6, 3); // asked, as before
                p.Enter(0, t + 5, Wait, 5, 3); p.Signal(2, t + 10, 5); p.Exit(0, t + 20, Wait, 5, 3); p.Exit(0, t + 21, 150, 0);
            }
            Ask(p, 0, 1, t, 6, 5, answered: false);
            p.Enter(1, t + 30, Wait, 6);
            p.Enter(2, t + 30, 350, 0); // computes
            p.Page(5 * Second);
            var page = p.Page(6 * Second);
            Expect(page, (100, true, expected), (102, false, ""));
            Require(page[101].DeadlockText == expected, $"{others} answers of another kind: {Say(page)}");
        }
    }

    // A circle of a lock and an event: a guess, as its weakest step.
    public static void Mixed()
    {
        var p = new Program(100, 200);
        ulong t = 100;
        for (int i = 0; i < 40; i++, t += 100)
            Ask(p, 0, 1, t, 6, 5);
        p.Enter(0, t + 5, 150, 0);
        p.Signal(0, t + 10, 6, 3);
        p.Enter(0, t + 25, Wait, 5, 3);
        p.Enter(1, t + 30, Lock, 9000); // the worker needs a lock the client has
        p.Owners[9000] = 100;
        p.Page(5 * Second);
        Expect(p.Page(6 * Second), (100, true, "probably deadlocked"), (101, true, "probably deadlocked"));
    }

    // A lock whose owner has no recorded calls (or has ended): said so, no circle.
    public static void UnknownOwner()
    {
        var p = new Program(100);
        p.Enter(0, 20, Lock, 9000);
        p.Owners[9000] = 4711;
        p.Page(5 * Second);
        var page = p.Page(6 * Second);
        Expect(page, (100, false, ""));
        Require(page[100].HeldById == 4711 && page[100].Overdue, "the owner's thread id is missing");
    }

    // A critical section's owner after it was handed on: read from the program, here this one. The runtime's table still
    // names the first one.
    public static unsafe void SectionOwner()
    {
        int pid = Environment.ProcessId;
        const int header = 64, apis = 64 * 64, mutes = 1024, locks = 4096;
        using var file = MemoryMappedFile.CreateNew($"Local\\ThreadInsight_{pid}_os", header + apis + mutes * 8 + locks * 16 + 4096);
        using var view = file.CreateViewAccessor();
        view.Write(0, 0x3153564C);
        view.Write(12, locks);
        var section = (byte*)NativeMemory.AllocZeroed(64);
        InitializeCriticalSection(section);
        uint first = 0, second = 0;
        using var firstHas = new ManualResetEventSlim(); using var firstGo = new ManualResetEventSlim();
        using var secondHas = new ManualResetEventSlim(); using var secondGo = new ManualResetEventSlim();
        var a = new Thread(() => { Thread.BeginThreadAffinity(); EnterCriticalSection(section); first = GetCurrentThreadId(); firstHas.Set(); firstGo.Wait(); LeaveCriticalSection(section); });
        var b = new Thread(() => { Thread.BeginThreadAffinity(); firstHas.Wait(); EnterCriticalSection(section); second = GetCurrentThreadId(); secondHas.Set(); secondGo.Wait(); LeaveCriticalSection(section); });
        a.Start(); b.Start();
        try
        {
            Require(firstHas.Wait(5000), "the first thread did not get the section");
            ulong at = (ulong)section;
            view.Write(header + apis + mutes * 8, at); // as the runtime notes it when a thread has to wait
            view.Write(header + apis + mutes * 8 + 8, first);
            using var os = OsBlock.TryOpen(pid) ?? throw new InvalidOperationException("no block");
            uint Owner(params ulong[] waitedFor) => os.ReadLockOwners(waitedFor).Owner.TryGetValue(at, out uint o) ? o : 0;
            Require(Owner(at) == first, "the first owner is not read");
            firstGo.Set();
            Require(secondHas.Wait(5000), "the second thread did not get the section");
            uint now = Owner(at);
            Require(now == second && first != second, $"first owner {first}, now {second}, read {now}");
            secondGo.Set(); b.Join();
            Require(Owner(at) == 0, "a section nobody has has an owner");
            var times = os.ReadLockOwners(new[] { at });
            Require(times.From != 0 && times.To >= times.From, "the time of the read is missing");
        }
        finally
        {
            firstGo.Set(); secondGo.Set(); a.Join(); b.Join();
            DeleteCriticalSection(section);
            NativeMemory.Free(section);
        }
    }
    [DllImport("kernel32.dll")] static extern unsafe void InitializeCriticalSection(byte* section);
    [DllImport("kernel32.dll")] static extern unsafe void EnterCriticalSection(byte* section);
    [DllImport("kernel32.dll")] static extern unsafe void LeaveCriticalSection(byte* section);
    [DllImport("kernel32.dll")] static extern unsafe void DeleteCriticalSection(byte* section);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
}
