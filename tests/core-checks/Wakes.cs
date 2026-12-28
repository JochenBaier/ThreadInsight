// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// Which thread ended a wait (src/ThreadInsight.Core/Wakes.cs): compared, link by link, with a reference that has all events at
// once and looks at every signal for every wait; the events given in random pieces, as the reader reads the rings.
using ThreadInsight.Core;

static class Wakes
{
    // Functions: 10-13 SetEvent1-4, 14 SignalObjectAndWait's signal part, 15 send, 16 PostThreadMessageW, 17 QueueUserAPC;
    // 20 WaitForSingleObject, 21 GetMessageW, 22 GetQueuedCompletionStatus, 23 recv, 24 SignalObjectAndWait, 25 an APC runs;
    // else Worker<f>::run.
    const ulong Set = 10, SoawSignal = 14, Send = 15, Post = 16, Queue = 17, Wait = 20, Message = 21, Port = 22, Recv = 23, Soaw = 24, ApcRuns = 25;
    const ulong Second = 1_000_000; // ticks
    static readonly string Source = Environment.ProcessPath!;
    static readonly Dictionary<ulong, FunctionInfo> Known = new();
    static FunctionInfo F(ulong f)
    {
        if (!Known.TryGetValue(f, out var info))
            Known[f] = info = f switch
            {
                >= 10 and < 14 => FunctionInfo.ForOs($"SetEvent{f - 9}", OsKind.Signal),
                SoawSignal => FunctionInfo.ForOs("SignalObjectAndWait (signal)", OsKind.Signal),
                Send => FunctionInfo.ForOs("send", OsKind.Write),
                Post => FunctionInfo.ForOs("PostThreadMessageW", OsKind.Signal),
                Queue => FunctionInfo.ForOs("QueueUserAPC", OsKind.Signal),
                Wait => FunctionInfo.ForOs("WaitForSingleObject", OsKind.Wait),
                Message => FunctionInfo.ForOs("GetMessageW", OsKind.Message),
                Port => FunctionInfo.ForOs("GetQueuedCompletionStatus", OsKind.Poll),
                Recv => FunctionInfo.ForOs("recv", OsKind.Read),
                Soaw => FunctionInfo.ForOs("SignalObjectAndWait", OsKind.Wait),
                ApcRuns => FunctionInfo.ForOs("QueueUserAPC (runs)", OsKind.ApcRun),
                _ => FunctionInfo.From(new FunctionSymbol(f, "checks", $"Worker{f}::run", $"Worker{f}", Source, true), (_, _) => null),
            };
        return info;
    }
    static RawEvent E(ulong t, ulong f, ulong o, int d, bool exit = false, bool failed = false) => new()
        { Tsc = t, Function = f, Object = o, DepthAndKind = ((ulong)d << 1) | (exit ? 1UL : 0) | (failed ? RawEvent.ExitFailed : 0) };
    static RawEvent Marker(ulong t, uint generation) => new() { Tsc = t, Function = 0, Object = generation };
    static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    // Threads (slots) with their events, given to a story piece by piece.
    sealed class Trace
    {
        public readonly List<RawEvent>[] Events;
        public readonly Dictionary<int, string> Kinds;
        public readonly int[] At;
        public Trace(int threads)
        {
            Events = Enumerable.Range(0, threads).Select(i => new List<RawEvent> { E(1, (ulong)(100 + i), 0, 1) }).ToArray();
            Kinds = Enumerable.Range(0, threads).ToDictionary(i => i, i => $"Worker{100 + i}::run");
            At = new int[threads];
        }
        public void Signal(int slot, ulong t, ulong on, ulong api = Set, bool failed = false, ulong returns = 1)
        {
            Events[slot].Add(E(t, api, on, 2));
            Events[slot].Add(E(t + returns, api, on, 2, true, failed));
        }
        public void Waits(int slot, ulong from, ulong to, ulong on, ulong api = Wait)
        {
            Events[slot].Add(E(from, api, on, 2));
            Events[slot].Add(E(to, api, on, 2, true));
        }
        // The events of a slot up to a time, from where its last piece ended.
        public SlotEvents? Piece(int slot, ulong to)
        {
            int from = At[slot];
            while (At[slot] < Events[slot].Count && Events[slot][At[slot]].Tsc <= to)
                At[slot]++;
            if (At[slot] == from)
                return null;
            uint generation = 1;
            foreach (var e in Events[slot].Take(from))
                if (e.IsNewThread) generation = (uint)e.Object;
            return new SlotEvents(slot, (uint)(100 + slot), Events[slot].GetRange(from, At[slot] - from).ToArray(), 0, generation);
        }
        public ulong End => Events.Max(e => e.Count > 0 ? e[^1].Tsc : 0);
    }

    static StoryBuilder Story() => new(Second, 1, (ulong)DateTime.UnixEpoch.AddYears(50).ToFileTimeUtc());
    static void Give(StoryBuilder story, Trace trace, IEnumerable<SlotEvents?> batch, ulong completeTo, ulong allReadTo = 0)
    {
        var generations = trace.Events.Select((e, slot) => (slot, e)).ToDictionary(x => x.slot,
            x => x.e.Take(Math.Max(1, trace.At[x.slot])).Where(e => e.IsNewThread).Select(e => (uint)e.Object).DefaultIfEmpty(1u).Last());
        story.Process(batch.Where(b => b != null).Select(b => b!).ToArray(), trace.Kinds, F, generations: generations, completeTo: completeTo, allReadTo: allReadTo);
    }
    // All at once, or in reads at random times; each ring is read a little later than the one before it, in an order of its own.
    static StoryBuilder Run(Trace trace, Random? random = null, int reads = 0, Action<StoryBuilder>? before = null)
    {
        var story = Story();
        before?.Invoke(story);
        Array.Clear(trace.At);
        var slots = Enumerable.Range(0, trace.Events.Length).ToArray();
        ulong end = trace.End;
        if (random != null)
            foreach (ulong start in Enumerable.Range(0, reads).Select(_ => (ulong)random.NextInt64((long)end)).OrderBy(t => t).ToList())
            {
                random.Shuffle(slots);
                ulong now = start;
                var batch = new List<SlotEvents?>();
                foreach (int slot in slots)
                    batch.Add(trace.Piece(slot, now += (ulong)random.Next(60)));
                Give(story, trace, batch, start); // an event at the time itself may come later
            }
        Give(story, trace, slots.Select(s => trace.Piece(s, ulong.MaxValue)).ToList(), random == null ? 0 : end + 1);
        Give(story, trace, Array.Empty<SlotEvents?>(), ulong.MaxValue);
        return story;
    }
    static Dictionary<string, long> Links(StoryBuilder story) =>
        story.CallTreeLinks(F).GroupBy(l => $"{l.FromThread} {l.Label} -> {l.ToThread}").ToDictionary(g => g.Key, g => g.Sum(l => l.Count));
    static long Count(StoryBuilder story) => story.CallTreeLinks(F).Sum(l => l.Count);
    // Who woke each wait last, and whom each signal woke last.
    static string Last(StoryBuilder story, Trace trace)
    {
        var ids = trace.Kinds.ToDictionary(k => k.Key, k => (uint)(100 + k.Key));
        var lines = new List<string>();
        void Walk(string thread, CallTreeNode n)
        {
            if (n.WokenBy != null || n.Wakes != null)
                lines.Add($"{thread} {n.Function} <- {n.WokenBy} -> {n.Wakes}");
            foreach (var c in n.Calls) Walk(thread, c);
        }
        foreach (var tree in story.CallTrees(trace.Kinds, ids, F, DateTime.UnixEpoch.AddYears(50).ToFileTimeUtc(), trace.End))
            Walk(tree.Thread, tree.Root);
        return string.Join("\n", lines.OrderBy(l => l, StringComparer.Ordinal));
    }
    static string Differences(Dictionary<string, long> got, Dictionary<string, long> expected) => string.Join("; ",
        got.Keys.Union(expected.Keys).Where(k => got.GetValueOrDefault(k) != expected.GetValueOrDefault(k)).OrderBy(k => k).Take(6)
            .Select(k => $"{k}: {got.GetValueOrDefault(k)}, should be {expected.GetValueOrDefault(k)}"));

    // ---- The reference: all events there, every signal looked at for every wait.

    static Dictionary<string, long> Reference(Trace trace, Dictionary<ulong, ulong>? peers = null)
    {
        var signals = new List<(ulong Tsc, int Slot, uint Generation, ulong Api, ulong On, bool Post)>();
        var waits = new List<(ulong From, ulong To, int Slot, uint Generation, ulong Api, List<ulong> On, bool Posts, bool All, HashSet<ulong> Reads)>();
        var queued = new Dictionary<ulong, (int Slot, uint Generation)>();
        var ran = new List<(ulong Token, int Slot, uint Generation)>();
        for (int slot = 0; slot < trace.Events.Length; slot++)
        {
            uint generation = 1;
            var reads = new HashSet<ulong>();
            var ev = trace.Events[slot];
            for (int i = 0; i < ev.Count; i++)
            {
                var e = ev[i];
                if (e.IsNewThread) { generation = (uint)e.Object; reads = new HashSet<ulong>(); continue; }
                if (e.IsExit) continue;
                // Its return, before another thread has the slot.
                int x = i + 1;
                while (x < ev.Count && !ev[x].IsNewThread && !(ev[x].IsExit && ev[x].Depth == e.Depth && ev[x].Function == e.Function)) x++;
                RawEvent? exit = x < ev.Count && !ev[x].IsNewThread ? ev[x] : null;
                bool signal = e.Function is >= 10 and <= 16;
                if (e.Function == SoawSignal && i + 3 < ev.Count) exit = ev[i + 3].Function == Soaw && ev[i + 3].IsExit ? ev[i + 3] : null;
                if (signal && !(exit is { Failed: true } f && f.Tsc - e.Tsc <= Second))
                {
                    ulong on = e.Object;
                    if (e.Function == Send && !(peers != null && peers.TryGetValue(e.Object, out on))) continue;
                    signals.Add((e.Tsc, slot, generation, e.Function, on, e.Function == Post));
                }
                if (e.Function == Queue) queued[e.Object] = (slot, generation);
                if (e.Function == ApcRuns) ran.Add((e.Object, slot, generation));
                if (e.Function == Recv && peers != null && peers.ContainsKey(e.Object)) reads.Add(e.Object);
                if (e.Function is >= 20 and <= 24 && exit is { Failed: false } end && !(x > i + 1 && ev[i + 1].Function == ApcRuns))
                {
                    if (end.WaitEnd is WaitEnd.TimedOut or WaitEnd.Failed or WaitEnd.Abandoned or WaitEnd.Apc) continue; // nobody's signal
                    var on = new List<ulong> { end.WaitEnd == WaitEnd.Signalled ? end.Object : e.Object };
                    if (end.WaitEnd == WaitEnd.All) on.AddRange(ev.Skip(i).Take(x - i).Where(o => o.IsWaitedObject).Select(o => o.Object));
                    waits.Add((e.Tsc, end.Tsc, slot, generation, e.Function, on, e.Function == Message && end.WaitEnd != WaitEnd.Signalled, end.WaitEnd == WaitEnd.All, new HashSet<ulong>(reads)));
                }
            }
        }
        var links = new Dictionary<string, long>();
        void Link(ulong api, int from, int to)
        {
            string key = $"Worker{100 + from}::run {F(api).Method} -> Worker{100 + to}::run";
            links[key] = links.GetValueOrDefault(key) + 1;
        }
        foreach (var w in waits)
        {
            var ended = signals.Where(s => s.Tsc >= w.From && s.Tsc <= w.To && !(s.Slot == w.Slot && s.Generation == w.Generation) &&
                (s.Post ? w.Posts && s.On == (ulong)(100 + w.Slot) : (!w.Posts || w.All) && (w.On.Contains(s.On) || w.Api == Port && w.Reads.Contains(s.On))))
                .OrderByDescending(s => s.Tsc).ThenByDescending(s => s.Slot).Take(1).ToList();
            if (ended.Count > 0)
                Link(ended[0].Api, ended[0].Slot, w.Slot);
        }
        foreach (var (token, slot, generation) in ran)
            if (queued.TryGetValue(token, out var q) && q != (slot, generation))
                Link(Queue, q.Slot, slot);
        return links;
    }

    static readonly Dictionary<ulong, ulong> Peers = new() { [701] = 801, [801] = 701, [702] = 802, [802] = 702 };
    static void WithSockets(StoryBuilder story) =>
        ((Dictionary<ulong, ulong>)typeof(StoryBuilder).GetField("_socketPairs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(story)!)
            .Union(Peers).ToList().ForEach(p => ((Dictionary<ulong, ulong>)typeof(StoryBuilder).GetField("_socketPairs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(story)!)[p.Key] = p.Value);

    // 8 threads that do anything (the last four get messages, the others come and go): signal the few objects, post, write to sockets, queue APCs, wait short and long, fail, take
    // long to return, end and give their slot to another thread.
    static Trace Random(int seed)
    {
        var r = new Random(seed);
        const int threads = 8;
        var trace = new Trace(threads);
        ulong token = 5000;
        var tokens = new List<(ulong Token, int To)>();
        var now = Enumerable.Range(0, threads).Select(_ => (ulong)r.Next(2, 100)).ToArray();
        var generation = Enumerable.Repeat(1u, threads).ToArray();
        for (int step = 0; step < 1500; step++)
        {
            int slot = Array.IndexOf(now, now.Min()); // in the order of time: an APC runs after it was queued
            var ev = trace.Events[slot];
            ulong t = now[slot] += (ulong)r.Next(1, 40);
            ulong on = 500 + (ulong)r.Next(4);
            ulong Long() => r.Next(8) == 0 ? (ulong)r.Next(100, 4000) : (ulong)r.Next(1, 60);
            switch (r.Next(14))
            {
                case 0: case 1: case 2:
                    trace.Signal(slot, t, on, Set + (ulong)r.Next(4), failed: r.Next(4) == 0, returns: now[slot] = Long());
                    now[slot] += t;
                    break;
                case 3:
                    trace.Signal(slot, t, 104 + (ulong)r.Next(4), Post, failed: r.Next(4) == 0);
                    now[slot] = t + 1;
                    break;
                case 4:
                    trace.Signal(slot, t, new ulong[] { 701, 801, 702, 802 }[r.Next(4)], Send);
                    now[slot] = t + 1;
                    break;
                case 5:
                    trace.Waits(slot, t, now[slot] = t + Long(), new ulong[] { 701, 801, 702, 802 }[r.Next(4)], Recv);
                    break;
                case 6:
                {
                    ulong end = t + 2 + Long(); // signals one object, waits for another; failed: at once, and nothing signalled
                    bool failed = r.Next(4) == 0;
                    ev.Add(E(t, SoawSignal, on, 2)); ev.Add(E(t, SoawSignal, on, 2, true));
                    ev.Add(E(t + 1, Soaw, 500 + (ulong)r.Next(4), 2)); ev.Add(E(end, Soaw, ev[^1].Object, 2, true, failed));
                    now[slot] = end;
                    break;
                }
                case 7:
                    trace.Signal(slot, t, ++token, Queue);
                    tokens.Add((token, r.Next(threads)));
                    now[slot] = t + 1;
                    break;
                case 8:
                {
                    // A wait in which the APCs queued to it run, if any.
                    var mine = tokens.Where(x => x.To == slot).ToList();
                    tokens.RemoveAll(x => x.To == slot);
                    ev.Add(E(t, Wait, on, 2));
                    foreach (var apc in mine) { ev.Add(E(++t, ApcRuns, apc.Token, 3)); ev.Add(E(++t, ApcRuns, apc.Token, 3, true)); }
                    ev.Add(E(now[slot] = t + Long(), Wait, on, 2, true));
                    break;
                }
                case 9 when slot < 4 && r.Next(6) == 0:
                    ev.Add(E(t, (ulong)(100 + slot), 0, 1, true));
                    ev.Add(Marker(t + 1, ++generation[slot]));
                    ev.Add(E(t + 2, (ulong)(100 + slot), 0, 1));
                    now[slot] = t + 2;
                    break;
                case 10 when slot >= 4:
                    trace.Waits(slot, t, now[slot] = t + Long(), 0, Message);
                    break;
                case 11:
                    trace.Waits(slot, t, now[slot] = t + Long(), on, Port);
                    break;
                default:
                    trace.Waits(slot, t, now[slot] = t + Long(), on);
                    break;
            }
        }
        return trace;
    }

    // The same with how each wait ended in its exit, as the runtime writes it (some without: an older runtime): timed out,
    // failed, an abandoned mutex, completion routines, one of several objects, all of several, input.
    static Trace WithEnds(Trace trace, int seed)
    {
        var r = new Random(seed);
        foreach (var ev in trace.Events)
            for (int i = 1; i < ev.Count; i++)
            {
                var e = ev[i];
                if (!e.IsExit || e.Function is not (Wait or Message or Port or Soaw) || e.Failed || r.Next(8) == 0)
                    continue;
                var end = ev[i - 1].Function == ApcRuns ? WaitEnd.Apc : r.Next(10) switch
                {
                    0 or 1 => WaitEnd.TimedOut, 2 => WaitEnd.Failed, 3 => WaitEnd.Apc, 4 => e.Function == Wait ? WaitEnd.Abandoned : WaitEnd.TimedOut,
                    5 or 6 when e.Function == Wait => WaitEnd.All, 5 when e.Function == Message => WaitEnd.All, 6 when e.Function == Message => WaitEnd.Input, _ => WaitEnd.Signalled,
                };
                if (end == WaitEnd.All && e.Function == Message) // its first object, in both of its events
                {
                    e.Object = 500 + (ulong)r.Next(4);
                    var start = ev[i - 1];
                    start.Object = e.Object;
                    ev[i - 1] = start;
                }
                if (end == WaitEnd.Signalled && (e.Function == Message || e.Function == Wait && r.Next(2) == 0))
                    e.Object = 500 + (ulong)r.Next(4); // another one than the first, which its start has
                ev[i] = Ends(e, end);
                for (int n = end == WaitEnd.All ? r.Next(4) : 0; n > 0; n--)
                    ev.Insert(i++, Ends(E(e.Tsc, e.Function, 500 + (ulong)r.Next(4), e.Depth + 1, true), WaitEnd.WaitedObject));
            }
        return trace;
    }
    static RawEvent Ends(RawEvent exit, WaitEnd end) { exit.DepthAndKind |= (ulong)end << 48; return exit; }

    public static void Reference() => Compared(seed => Random(seed));
    public static void ReferenceWithEnds() => Compared(seed => WithEnds(Random(seed), seed));

    static void Compared(Func<int, Trace> make)
    {
        long all = 0;
        for (int seed = 1; seed <= 60; seed++)
        {
            var trace = make(seed);
            var expected = Reference(trace, Peers);
            all += expected.Values.Sum();
            var whole = Run(trace, before: WithSockets);
            string diff = Differences(Links(whole), expected);
            Require(diff == "", $"trace {seed}, all at once: {diff}");
            string last = Last(whole, trace);
            var random = new Random(seed);
            foreach (int reads in new[] { 1, 3, 20, 300 })
            {
                var pieces = Run(trace, random, reads, WithSockets);
                diff = Differences(Links(pieces), expected);
                Require(diff == "", $"trace {seed} in {reads} reads: {diff}");
                string got = Last(pieces, trace);
                Require(got == last, $"trace {seed} in {reads} reads: the last wakers are other ones:\n{got}\n--- all at once:\n{last}");
            }
        }
        Require(all > 5000, $"the traces have only {all} wakes");
    }

    // A semaphore released once, three threads wait for it, two of them in vain.
    public static void OneRelease()
    {
        foreach (bool known in new[] { true, false })
        {
            var t = new Trace(4);
            for (int waiter = 0; waiter < 3; waiter++)
            {
                t.Waits(waiter, 10, 100 + (ulong)waiter, 555);
                if (known) t.Events[waiter][^1] = Ends(t.Events[waiter][^1], waiter == 1 ? WaitEnd.Signalled : WaitEnd.TimedOut);
            }
            t.Signal(3, 60, 555);
            var story = Run(t);
            string links = string.Join(", ", Links(story).Select(l => $"{l.Key} x{l.Value}"));
            if (!known) // an older runtime: any of them may be the one
            {
                Require(Count(story) == 3, "without the results: " + links);
                continue;
            }
            Require(links == "Worker103::run SetEvent1 -> Worker101::run x1", links);
            var ends = story.CallTrees(t.Kinds, t.Kinds.ToDictionary(k => k.Key, k => (uint)(100 + k.Key)), F, DateTime.UnixEpoch.AddYears(50).ToFileTimeUtc(), t.End)
                .ToDictionary(x => x.Thread, x => x.Root.Calls.Single(c => c.Function == "WaitForSingleObject" || c.Function.StartsWith("SetEvent")));
            Require(ends["Worker100::run"].WaitEnds == "timed out: 1 of 1" && ends["Worker101::run"].WaitEnds == null && ends["Worker101::run"].WaitsKnown == 1,
                $"shown: {ends["Worker100::run"].WaitEnds} / {ends["Worker101::run"].WaitEnds}");
        }
    }

    // The objects of a wait for all of them are no calls: counts, times and places are as without them.
    public static void WaitedObjects()
    {
        string Tree(bool named)
        {
            var t = new Trace(2);
            for (ulong at = 10; at < 1000; at += 100)
            {
                t.Waits(0, at, at + 60, 555);
                var exit = Ends(t.Events[0][^1], WaitEnd.All);
                t.Events[0].RemoveAt(t.Events[0].Count - 1);
                if (named)
                    for (ulong o = 556; o < 560; o++) t.Events[0].Add(Ends(E(at + 60, Wait, o, 3, true), WaitEnd.WaitedObject));
                t.Events[0].Add(exit);
                t.Signal(1, at + 20, 555);
                t.Signal(1, at + 50, 557, Set + 1);
            }
            var story = Run(t);
            string links = string.Join(", ", Links(story).Select(l => $"{l.Key} x{l.Value}"));
            string expected = named ? "Worker101::run SetEvent2 -> Worker100::run x10" : "Worker101::run SetEvent1 -> Worker100::run x10";
            Require(links == expected, $"named: {named}: {links}");
            var text = new List<string>();
            void Walk(CallTreeNode n) { text.Add($"{n.Function} d{n.Depth} x{n.Count} {n.AverageMs:0.0000} {n.WaitShare:0.000}"); foreach (var c in n.Calls) Walk(c); }
            foreach (var tree in story.CallTrees(t.Kinds, t.Kinds.ToDictionary(k => k.Key, k => (uint)(100 + k.Key)), F, DateTime.UnixEpoch.AddYears(50).ToFileTimeUtc(), t.End))
                Walk(tree.Root);
            return string.Join("\n", text);
        }
        string with = Tree(true), without = Tree(false);
        Require(with == without && with.Contains("WaitForSingleObject d2 x10"), $"with them:\n{with}\nwithout:\n{without}");
    }

    // ---- Single cases

    // However many signals there are, and however they come.
    public static void Many()
    {
        foreach (int n in new[] { 255, 256, 257, 16383, 16384, 16385, 40000 })
            foreach (bool post in new[] { false, true })
            {
                var t = new Trace(2);
                for (int i = 0; i < n; i++)
                {
                    ulong at = 10 + (ulong)i * 10;
                    t.Waits(1, at, at + 6, post ? 0UL : 555, post ? Message : Wait);
                    t.Signal(0, at + 3, post ? 101UL : 555, post ? Post : Set);
                }
                long links = Count(Run(t));
                Require(links == n, $"{n} {(post ? "messages" : "signals")} in one update: {links} wakes");
                links = Count(Run(t, new Random(n), 40));
                Require(links == n, $"{n} {(post ? "messages" : "signals")} in 41: {links} wakes");
            }
    }

    // The signal that ended the wait is read one update after an earlier one.
    public static void LaterRead()
    {
        var t = new Trace(3);
        t.Waits(0, 10, 100, 555);
        t.Signal(1, 20, 555);
        t.Signal(2, 90, 555);
        var story = Story();
        Give(story, t, new[] { t.Piece(0, 1000), t.Piece(1, 1000), t.Piece(2, 1) }, 5);
        Require(Count(story) == 0, "decided before all events were there");
        Give(story, t, new[] { t.Piece(2, 1000) }, 1000);
        string links = string.Join(", ", Links(story).Keys);
        Require(links == "Worker102::run SetEvent1 -> Worker100::run", $"woken by: {links}");
    }

    // An update without events decides what it can: the threads all wait now.
    public static void Quiet()
    {
        var t = new Trace(2);
        t.Waits(0, 10, 100, 555);
        t.Signal(1, 90, 555);
        var story = Story();
        Give(story, t, new[] { t.Piece(0, 1000), t.Piece(1, 1000) }, 100); // the wait's end may have another event at its time
        Require(Count(story) == 0, "decided before all events were there");
        Give(story, t, Array.Empty<SlotEvents?>(), 101);
        Require(Count(story) == 1, $"{Count(story)} wakes after a quiet update");
    }

    // The newest signal fails, and that is read later: the same thread's one before it ended the wait, or another's, or none.
    public static void Failed()
    {
        foreach (var (before, other, expected) in new[] { (true, true, "101"), (false, true, "102"), (true, false, "101"), (false, false, "") })
        {
            var t = new Trace(3);
            t.Waits(0, 5, 40, 555);
            if (other) t.Signal(2, 8, 555);
            if (before) t.Signal(1, 10, 555);
            t.Signal(1, 30, 555, failed: true, returns: 30);
            var story = Story();
            Give(story, t, new[] { t.Piece(0, 45), t.Piece(1, 45), t.Piece(2, 45) }, 45);
            Require(Count(story) == 0, "a signal that has not returned yet ended a wait for good");
            Give(story, t, new[] { t.Piece(1, 100) }, 100);
            string woken = string.Join(", ", story.CallTreeLinks(F).Select(l => $"{l.FromThread[6..9]}x{l.Count}"));
            Require(woken == (expected == "" ? "" : expected + "x1"), $"before: {before}, other: {other}: woken by '{woken}'");
        }
    }

    // A signal call that does not return (its thread waits in it): the waits it ended are decided a second later, the
    // others at once.
    public static void NotReturned()
    {
        var t = new Trace(4);
        t.Waits(0, 5, 40, 555);
        t.Waits(3, 5, 40, 556);
        t.Signal(2, 30, 556);
        t.Events[1].Add(E(30, SoawSignal, 555, 2)); t.Events[1].Add(E(30, SoawSignal, 555, 2, true));
        t.Events[1].Add(E(31, Soaw, 557, 2));
        var story = Story();
        Give(story, t, Enumerable.Range(0, 4).Select(s => t.Piece(s, 1000)), 1000);
        Require(Count(story) == 1, $"{Count(story)} wakes with the signal's call still running, the other one should be there");
        t.Waits(3, Second / 2, Second * 2, 558); // the time goes on
        Give(story, t, new[] { t.Piece(3, Second * 2) }, Second * 2);
        Require(Links(story).GetValueOrDefault("Worker101::run SignalObjectAndWait (signal) -> Worker100::run") == 1, "its wake is missing after a second");
    }

    // A thread after another in its slot: woken by the thread before it, and the earlier one keeps its name.
    public static void SlotReuse()
    {
        var t = new Trace(2);
        t.Events[0].Clear();
        t.Events[0].AddRange(new[] { E(1, 300, 0, 1), E(50, Set, 555, 2), E(51, Set, 555, 2, true), E(60, 300, 0, 1, true),
            Marker(70, 2), E(71, 301, 0, 1), E(80, Wait, 556, 2) });
        t.Waits(1, 10, 55, 555);
        t.Signal(1, 90, 556);
        t.Events[0].Add(E(100, Wait, 556, 2, true));
        t.Kinds[0] = "Worker300::run";
        var story = Story();
        Give(story, t, new[] { t.Piece(0, 65), t.Piece(1, 65) }, 65);
        t.Kinds[0] = "Worker301::run";
        Give(story, t, new[] { t.Piece(0, 200), t.Piece(1, 200) }, 200);
        string last = Last(story, t);
        Require(last.Contains("Worker101::run WaitForSingleObject <- Worker300::run"), $"the thread that left the slot lost its name:\n{last}");
        Require(last.Contains("Worker301::run WaitForSingleObject <- Worker101::run"), $"the new thread's waker:\n{last}");
    }

    // A thread's end and the next one in its slot in one read: the read has the new one's id, the messages to it did not end
    // the old one's wait.
    public static void MessagesAfterReuse()
    {
        foreach (bool known in new[] { false, true })
        {
            var story = Story();
            var kinds = new Dictionary<int, string> { [0] = "Worker100::run", [1] = "Worker101::run" };
            var old = new[] { E(1, 100, 0, 1), E(10, Message, 0, 2), E(40, Message, 0, 2, true), E(50, 100, 0, 1, true) };
            var next = new[] { Marker(60, 2), E(61, 100, 0, 1), E(70, Message, 0, 2), E(90, Message, 0, 2, true) };
            var posts = new SlotEvents(1, 101, new[] { E(1, 101, 0, 1), E(20, Post, 4711, 2), E(21, Post, 4711, 2, true), E(30, Post, 4712, 2), E(31, Post, 4712, 2, true),
                E(80, Post, 4712, 2), E(81, Post, 4712, 2, true) }, 0, 1);
            var first = new Dictionary<int, uint> { [0] = 1, [1] = 1 };
            var second = new Dictionary<int, uint> { [0] = 2, [1] = 1 };
            if (known) // the old thread was read before
            {
                story.Process(new[] { new SlotEvents(0, 4711, old[..1], 0, 1) }, kinds, F, generations: first);
                story.Process(new[] { new SlotEvents(0, 4712, old[1..].Concat(next).ToArray(), 0, 1), posts }, kinds, F, generations: second);
            }
            else
                story.Process(new[] { new SlotEvents(0, 4712, old.Concat(next).ToArray(), 0, 1), posts }, kinds, F, generations: second);
            Require(Count(story) == (known ? 2 : 1), $"{Count(story)} wakes, the old thread's id {(known ? "known" : "not known")}");
        }
    }

    // Events held because their thread's kind is not known yet (only start-up code so far): its signals are waited for.
    public static void Held()
    {
        Known[900] = FunctionInfo.From(new FunctionSymbol(900, "checks", "`dynamic initializer for 't_log''", null, null, true), (_, _) => null);
        var t = new Trace(2);
        t.Events[0].Clear();
        t.Events[0].AddRange(new[] { E(1, 900, 0, 1), E(50, Set, 555, 2), E(51, Set, 555, 2, true), E(60, 900, 0, 1, true), E(5000, 100, 0, 1) });
        t.Waits(1, 10, 55, 555);
        t.Kinds.Remove(0);
        var story = Story();
        Give(story, t, new[] { t.Piece(0, 100), t.Piece(1, 100) }, 100);
        for (int i = 0; i < 6; i++)
            Give(story, t, Array.Empty<SlotEvents?>(), 200 + (ulong)i);
        Require(story.HeldEvents > 0 && Count(story) == 0, "the thread's events are not held");
        t.Kinds[0] = "Worker100::run";
        Give(story, t, new[] { t.Piece(0, 6000) }, 6000);
        Require(Count(story) == 1, $"{Count(story)} wakes once the signalling thread's kind is known");
    }

    // A thread that ran only start-up code signals, after another thread did: the wait has no waker shown (the signal's
    // thread is in no tree), not the other thread. Given up after 20 updates, or once its slot has another thread: then
    // the wait is decided in the same update.
    public static void LeftOut()
    {
        Known[900] = FunctionInfo.From(new FunctionSymbol(900, "checks", "`dynamic initializer for 't_log''", null, null, true), (_, _) => null);
        foreach (bool reused in new[] { false, true })
        {
            var t = new Trace(3);
            t.Events[0].Clear();
            t.Events[0].AddRange(new[] { E(1, 900, 0, 1), E(50, Set, 555, 2), E(51, Set, 555, 2, true), E(60, 900, 0, 1, true) });
            t.Signal(2, 30, 555);
            t.Waits(1, 10, 55, 555);
            t.Signal(2, 70, 556);
            t.Waits(1, 65, 75, 556);
            t.Kinds.Remove(0);
            if (reused)
                t.Events[0].AddRange(new[] { Marker(62, 2), E(63, 300, 0, 1) });
            var story = Story();
            Give(story, t, new[] { t.Piece(0, 100), t.Piece(1, 100), t.Piece(2, 100) }, 100);
            for (int i = 0; !reused && i < 22; i++)
                Give(story, t, Array.Empty<SlotEvents?>(), 200 + (ulong)i);
            var links = Links(story);
            Require(story.HeldEvents == 0 && links.Count == 1 && links.GetValueOrDefault("Worker102::run SetEvent1 -> Worker101::run") == 1,
                $"slot {(reused ? "used again" : "kept")}: {story.HeldEvents} events held, links {string.Join(", ", links)}");
        }
    }

    // Objects that come and go leave nothing behind; a signal a thread still waits for since before it stays.
    public static void Forgotten()
    {
        var t = new Trace(3);
        var story = Story();
        t.Events[1].Add(E(5, Wait, 777, 2));
        t.Signal(2, 10, 777);
        ulong at = 100;
        for (int update = 0; update < 400; update++)
        {
            for (int i = 0; i < 500; i++, at += 50)
                t.Signal(0, at, 100_000 + at);
            Give(story, t, new[] { t.Piece(0, at), t.Piece(1, at), t.Piece(2, at) }, at);
        }
        Require(story.SignalledObjects < 50_000, $"the signals of {story.SignalledObjects} of 200,000 objects are kept");
        t.Events[1].Add(E(at + 1, Wait, 777, 2, true));
        Give(story, t, new[] { t.Piece(1, at + 10) }, at + 10);
        Require(Links(story).GetValueOrDefault("Worker102::run SetEvent1 -> Worker101::run") == 1, "the signal of a long wait was forgotten");
    }

    // A wait for all of two objects that takes long: one is signalled early, then many others, the last one by something not
    // seen (a process that ended). Its objects are known from its start: the signal is kept.
    public static void LongWaitForAll()
    {
        foreach (int others in new[] { 1000, 5000 })
            foreach (bool cut in new[] { false, true })
            {
                var t = new Trace(3);
                t.Events[1].Add(E(5, Wait, 777, 2));
                t.Events[1].Add(Ends(E(5, Wait, 778, 3, true), WaitEnd.WaitedObject));
                t.Signal(2, 10, 778);
                ulong at = 100;
                for (int i = 0; i < others; i++, at += 1000)
                    t.Signal(0, at, 100_000 + at);
                at += 2 * Second;
                t.Events[1].Add(Ends(E(at, Wait, 777, 2, true), WaitEnd.All));
                var story = Story();
                if (cut)
                    Give(story, t, new[] { t.Piece(0, at - 1), t.Piece(1, at - 1), t.Piece(2, at - 1) }, at - 1);
                Give(story, t, new[] { t.Piece(0, at), t.Piece(1, at), t.Piece(2, at) }, at + 1);
                Require(Links(story).GetValueOrDefault("Worker102::run SetEvent1 -> Worker101::run") == 1, $"{others} other signals, cut: {cut}: no wake");
                Require(story.SignalledObjects < 5000 || !cut, $"{story.SignalledObjects} objects kept");
            }
    }

    // A signal call that failed at once, its return in a ring that can't be read for over a second: taken for one that
    // happened, then read to have failed. The wake it was given is another's: said, once.
    public static void FailedTooLate()
    {
        // The other thread released the mutex, thread 101 could not (not its owner). How thread 101's events come: its call
        // and its return each in the read at once (0), or late (1).
        foreach (var (call, returned, late, waker) in new[] { (0, 0, 0, 102), (0, 1, 1, 101), (1, 2, 1, 102), (1, 1, 0, 102) })
        {
            var t = new Trace(4);
            t.Waits(0, 100, 300, 100);
            t.Signal(2, 150, 100);
            t.Signal(1, 200, 100, failed: true);
            t.Waits(3, 50, 5 * Second + 10, 100);
            t.Signal(2, 2 * Second, 999);
            t.Signal(2, 5 * Second, 999);
            var story = Story();
            SlotEvents? Of101(int read) => t.Piece(1, returned <= read ? 201UL : call <= read ? 200UL : 150UL);
            ulong All(int read) => returned <= read ? 0UL : 150UL;
            Give(story, t, new[] { t.Piece(0, 301), Of101(0), t.Piece(2, 152) }, returned == 0 ? 302UL : 201UL, All(0));
            Give(story, t, new[] { t.Piece(2, 2 * Second + 2), null }, 2 * Second + 1, All(0));
            Give(story, t, new[] { Of101(1) }, 2 * Second + 5, All(1));
            Give(story, t, new[] { t.Piece(2, 5 * Second + 2) }, 5 * Second + 1, All(1));
            Give(story, t, new[] { Of101(2) }, 5 * Second + 5);
            string how = $"its call read in {call}, its return in {returned}";
            Require(Links(story).Keys.SequenceEqual(new[] { $"Worker{waker}::run SetEvent1 -> Worker100::run" }), $"{how}: {string.Join(", ", Links(story).Keys)}");
            Require(story.WakesTooLate == late, $"{how}: {story.WakesTooLate} said to be too late, not {late}");
            // A wait decided after that: not the failed one's.
            Give(story, t, new[] { t.Piece(3, 6 * Second) }, 6 * Second);
            Require(Links(story).GetValueOrDefault("Worker102::run SetEvent1 -> Worker103::run") == 1 && Count(story) == 2, $"{how}, then another wait: {string.Join(", ", Links(story).Keys)}");
        }
        // The end of a wait that comes too late.
        {
            var t = new Trace(3);
            t.Waits(0, 100, 300, 100);
            t.Signal(2, 150, 100);
            t.Signal(2, 2 * Second, 999);
            var story = Story();
            Give(story, t, new[] { t.Piece(0, 200), t.Piece(2, 3 * Second) }, 2 * Second + 1, 201);
            Require(story.WakesTooLate == 0, "a wait's end is too late before it came");
            Give(story, t, new[] { t.Piece(0, 3 * Second) }, 3 * Second);
            Require(story.WakesTooLate == 1, $"a wait's end: {story.WakesTooLate} too late, not 1");
        }
        // Too many undecided ones: decided with what is there, the same. (Their own signals are on time, those after it late.)
        {
            var t = new Trace(3);
            t.Waits(0, 100, 300, 100);
            t.Signal(1, 200, 100, failed: true);
            for (ulong i = 0; i <= 2_000_000; i++)
                t.Events[2].Add(E(400 + i, Set, 999, 2));
            var story = Story();
            Give(story, t, new[] { t.Piece(0, 301), t.Piece(1, 200), t.Piece(2, 3 * Second) }, 150);
            Require(Count(story) == 1 && story.WakesTooLate == 0, $"too many: {Count(story)} wakes, {story.WakesTooLate} too late at first");
            t.Signal(1, 500, 100);
            Give(story, t, new[] { t.Piece(1, 600) }, 3 * Second);
            Require(Count(story) == 1 && story.WakesTooLate == 2, $"too many: {Count(story)} wakes, {story.WakesTooLate} too late, not 2");
        }
        // One call that signals and waits for long: it returned after 5 s, also with a failure of its wait. Not a signal that failed.
        foreach (bool failed in new[] { false, true })
        {
            var t = new Trace(3);
            t.Waits(0, 100, 300, 100);
            t.Events[1].AddRange(new[] { E(200, SoawSignal, 100, 2), E(201, SoawSignal, 100, 2, true), E(202, Soaw, 500, 2), E(5 * Second, Soaw, 500, 2, true, failed) });
            t.Signal(2, 2 * Second, 999);
            var story = Story();
            Give(story, t, new[] { t.Piece(0, 301), t.Piece(1, 203), t.Piece(2, 2) }, 302);
            Give(story, t, new[] { t.Piece(2, 3 * Second) }, 3 * Second, 302);
            Give(story, t, new[] { t.Piece(1, 6 * Second) }, 6 * Second);
            Require(Count(story) == 1 && story.WakesTooLate == 0, $"signals and waits for 5 s: {Count(story)} wakes, {story.WakesTooLate} too late");
        }
        // Another thread has the slot, the return was never read: what that one does is not the old one's return.
        {
            var t = new Trace(3);
            t.Waits(0, 100, 300, 100);
            t.Events[1].Add(E(200, Set, 100, 2));
            t.Events[1].AddRange(new[] { Marker(3 * Second, 2), E(3 * Second + 1, 101, 0, 1), E(3 * Second + 2, Set, 100, 2), E(3 * Second + 3, Set, 100, 2, true, true) });
            t.Signal(2, 2 * Second, 999);
            var story = Story();
            Give(story, t, new[] { t.Piece(0, 301), t.Piece(1, 201), t.Piece(2, 2) }, 201);
            Give(story, t, new[] { t.Piece(2, 3 * Second) }, 2 * Second + 1, 201);
            Give(story, t, new[] { t.Piece(1, 4 * Second) }, 4 * Second);
            Require(Count(story) == 1 && story.WakesTooLate == 0, $"another thread in its slot: {Count(story)} wakes, {story.WakesTooLate} too late");
        }
    }

    // A wait for all of two objects, one of them released in time; then released again (by how many calls, of one or two
    // threads), which fails: it was released already. Their returns are read late, the calls are taken for ones that
    // happened: the first release must still be there when the wait ends. How the returns end:
    // all failed, or the last call of thread 101 happened after all.
    public static void AssumedKeepsOthers()
    {
        foreach (int threads in new[] { 1, 2 })
            foreach (bool forced in new[] { false, true })
                foreach (bool failed in new[] { true, false })
                {
                    if (forced && (threads == 2 || !failed))
                        continue; // two million events take a second
                    var t = new Trace(5);
                    t.Events[0].Add(E(100, Wait, 100, 2));
                    t.Events[0].Add(Ends(E(101, Wait, 101, 3, true), WaitEnd.WaitedObject));
                    t.Signal(1, 150, 100);
                    t.Signal(1, 200, 100, failed: failed);
                    if (threads == 2)
                    {
                        t.Signal(3, 160, 100);
                        t.Signal(3, 210, 100, failed: failed);
                    }
                    t.Signal(2, 2 * Second, 999);
                    if (forced)
                        for (ulong i = 0; i <= 2_000_000; i++)
                            t.Events[4].Add(E(400 + i, Set, 998, 2));
                    t.Events[0].Add(Ends(E(4 * Second, Wait, 100, 2, true), WaitEnd.All));
                    string how = $"{threads} thread(s), {(forced ? "too many events" : "a ring not read")}, {(failed ? "failed" : "happened")}";
                    var story = Story();
                    Give(story, t, new[] { t.Piece(0, 101), t.Piece(1, 200), t.Piece(3, 210) }, 200, 200);
                    Give(story, t, new[] { t.Piece(2, 3 * Second), t.Piece(4, 3 * Second) }, forced ? 200UL : 2 * Second + 10, 200);
                    Give(story, t, new[] { t.Piece(1, Second), t.Piece(3, Second) }, 3 * Second, 3 * Second);
                    // (Released by others since: what came out meanwhile is cleaned up.)
                    Give(story, t, new[] { t.Piece(0, 5 * Second) }, 5 * Second, 5 * Second);
                    string waker = threads == 2 ? "Worker103" : "Worker101";
                    Require(Links(story).GetValueOrDefault($"{waker}::run SetEvent1 -> Worker100::run") == 1 && Count(story) == 1, $"{how}: {string.Join(", ", Links(story).Keys)}");
                    Require(story.WakesTooLate == (failed ? threads : 0), $"{how}: {story.WakesTooLate} said to be too late");
                }
        // Many releases whose returns are read one read later each: no more than one of them is kept for its thread besides
        // the last that happened, and none for good.
        {
            var t = new Trace(2);
            var story = Story();
            ulong at = 1000;
            for (int i = 0; i < 100; i++, at += 2 * Second)
            {
                t.Signal(1, at, 100);
                Give(story, t, new[] { t.Piece(1, at) }, at + 3 * Second / 2, at);
            }
            Require(story.SignalsKept <= 3, $"{story.SignalsKept} of 100 signals kept");
        }
    }

    // Several APCs in one wait: each queuer is linked, the wait counts once as woken (the usual waker needs half of them).
    // What the waiting thread signals itself, in its wait (an APC, a window procedure), did not end it: the signal before
    // it, of another thread, did.
    public static void OwnSignal()
    {
        var t = new Trace(2);
        t.Events[0].Add(E(10, Wait, 555, 2));
        t.Signal(1, 20, 555);
        for (ulong at = 30; at < 50; at += 5) { t.Events[0].Add(E(at, Set, 555, 3)); t.Events[0].Add(E(at + 1, Set, 555, 3, true)); }
        t.Events[0].Add(E(60, Wait, 555, 2, true));
        var story = Run(t);
        Require(Count(story) == 1 && Last(story, t).Contains("Worker100::run WaitForSingleObject <- Worker101::run"), $"{Count(story)} wakes:\n{Last(story, t)}");
    }

    public static void Apcs()
    {
        Apcs(3, true);
        Apcs(21, false);
    }

    static void Apcs(int timeouts, bool usual)
    {
        var t = new Trace(2);
        var e = t.Events[0];
        ulong at = 20;
        // A function that sends its request and waits for the answer; the last one for good.
        void Asks()
        {
            e.Add(E(at - 12, 150, 0, 2));
            e.Add(E(at - 10, Set, 777, 3)); e.Add(E(at - 9, Set, 777, 3, true));
            e.Add(E(at, Wait, 555, 3));
        }
        // ... with three APCs of the other thread in the wait, or it times out. 10 of 13 or of 31 ended by the other thread,
        // though 30 APCs ran.
        for (int i = 0; i < 10 + timeouts; i++, at += 100)
        {
            Asks();
            for (ulong k = 0; k < 3 && i < 10; k++)
            {
                t.Signal(1, at + 10 + 2 * k, 5000 + at + k, Queue);
                e.Add(E(at + 20 + 2 * k, ApcRuns, 5000 + at + k, 4)); e.Add(E(at + 21 + 2 * k, ApcRuns, 5000 + at + k, 4, true));
            }
            e.Add(E(at + 50, Wait, 555, 3, true)); e.Add(E(at + 51, 150, 0, 2, true));
        }
        Asks();
        t.Events[1].Add(E(at, Wait, 556, 2));
        var story = Run(t);
        Require(Count(story) == 30, $"{Count(story)} of 30 APCs linked");
        var ids = new Dictionary<int, uint> { [0] = 100, [1] = 101 };
        var chain = story.CallTrees(t.Kinds, ids, F, DateTime.UnixEpoch.AddYears(50).ToFileTimeUtc(), at + 10 * Second).Single(x => x.Thread == "Worker100::run");
        Require(chain.Chain.Any(c => c.Thread == "Worker101::run") == usual,
            $"10 of {10 + timeouts} waits ended by a thread: it is {(usual ? "" : "not ")}the usual waker; {string.Join(" | ", chain.Chain.Select(c => $"{c.Thread} {c.Text}"))}");
    }

    // The answer usually comes just before the wait begins: the wait does not block, and says nothing about who ends those
    // that do. Such a deadlock is seen too.
    public static void BeforeTheWait()
    {
        var t = new Trace(2);
        ulong at = 1000;
        for (int i = 0; i < 200; i++, at += 1000)
        {
            bool blocks = i % 10 == 0;
            t.Waits(1, blocks ? at : at + 12, at + 14 + (blocks ? 10UL : 0), 6);
            t.Events[0].Add(E(at + 5, 150, 0, 2));
            t.Events[0].Add(E(at + 10, Set, 6, 3)); t.Events[0].Add(E(at + 11, Set, 6, 3, true));
            t.Signal(1, at + 40, 5);
            ulong from = blocks ? at + 20 : at + 43;
            t.Events[0].Add(E(from, Wait, 5, 3)); t.Events[0].Add(E(blocks ? at + 60 : at + 45, Wait, 5, 3, true));
            t.Events[0].Add(E(at + 70, 150, 0, 2, true));
        }
        t.Events[1].Add(E(at, Wait, 6, 2)); // and once the answer is forgotten
        t.Events[0].Add(E(at + 5, 150, 0, 2));
        t.Events[0].Add(E(at + 10, Set, 6, 3)); t.Events[0].Add(E(at + 11, Set, 6, 3, true));
        t.Events[1].Add(E(at + 20, Wait, 6, 2, true));
        t.Events[1].Add(E(at + 30, Wait, 6, 2));
        t.Events[0].Add(E(at + 25, Wait, 5, 3));
        var story = Run(t);
        var ids = new Dictionary<int, uint> { [0] = 100, [1] = 101 };
        var trees = story.CallTrees(t.Kinds, ids, F, DateTime.UnixEpoch.AddYears(50).ToFileTimeUtc(), at + 10 * Second);
        string said = string.Join("; ", trees.Select(x => $"{x.Thread} '{x.DeadlockText}' {string.Join(" | ", x.Chain.Select(c => c.Text))}"));
        Require(trees.Count == 2 && trees.All(x => x.DeadlockText == "probably deadlocked"), said);
    }
}
