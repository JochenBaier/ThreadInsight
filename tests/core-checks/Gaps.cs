// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// Where events were lost: a call after the gap is not inside the calls before it. In the events held for a thread whose
// kind is not known yet (Story.cs), and where the runtime had no memory for a ring's next part (SharedBlock.cs).
using ThreadInsight.Core;

static class Gaps
{
    // 7, 8, 9: initializers (start-up code), 1: Worker::run (the thread's kind), 2-6: what it calls.
    static FunctionInfo F(ulong f) => FunctionInfo.From(new FunctionSymbol(f, "checks",
        f switch { 7 => "`dynamic initializer for 't_log''", 8 => "`dynamic initializer for 't_name''", 9 => "`dynamic initializer for 't_id''", 1 => "Worker::run", _ => $"Worker::step{f}" }, "Worker", Environment.ProcessPath, true), (_, _) => null);
    static RawEvent E(ulong f, int depth, ulong t, bool exit = false) => new() { Function = f, Tsc = t, DepthAndKind = ((ulong)depth << 1) | (exit ? 1UL : 0) };
    static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    static string Tree(StoryBuilder story)
    {
        var text = new System.Text.StringBuilder();
        void Add(CallTreeNode n, int depth)
        {
            text.Append(new string(' ', 2 * depth)).Append(n.Function).Append(" x").Append(n.Count).Append(n.Returned ? " returned" : "").Append('\n');
            foreach (var c in n.Calls.OrderBy(c => c.Function, StringComparer.Ordinal)) Add(c, depth + 1);
        }
        foreach (var t in story.CallTrees(new(), new(), F, DateTime.UnixEpoch.AddYears(50).ToFileTimeUtc(), 1_000_000).OrderBy(t => t.Thread, StringComparer.Ordinal))
        {
            text.Append(t.Thread).Append('\n');
            Add(t.Root, 1);
        }
        return text.ToString();
    }

    // The updates (each some reads) given to two stories: one knows the thread's kind from the start, one from update `named` on.
    static (string Known, string Held, StoryBuilder Story) Both(SlotEvents[][] updates, int named)
    {
        var kinds = new Dictionary<int, string> { [0] = "Worker::run" };
        var generations = new Dictionary<int, uint> { [0] = 2 };
        StoryBuilder Story() => new(1000, 1, (ulong)DateTime.UnixEpoch.AddYears(50).ToFileTimeUtc());
        StoryBuilder known = Story(), held = Story();
        for (int u = 0; u < updates.Length; u++)
        {
            known.Process(updates[u], kinds, F, generations: generations);
            // The slot has another thread by now (generation 3): this one's kind comes from its events only.
            held.Process(updates[u], u < named ? new Dictionary<int, string>() : kinds, F, generations: u < named ? new Dictionary<int, uint> { [0] = 3 } : generations);
        }
        return (Tree(known), Tree(held), held);
    }
    static SlotEvents Read(ulong lost, params RawEvent[] events) => new(0, 123, events, lost, 2);

    // The gap in a read of its own, between two held reads: the worker's calls hung below the initializer.
    public static void InHeldEvents()
    {
        foreach (var (what, updates) in new[]
        {
            ("a gap in a read of its own", new[] { new[] { Read(0, E(7, 1, 1)) }, new[] { Read(3) }, new[] { Read(0, E(1, 2, 5), E(5, 3, 6), E(5, 3, 7, true)) } }),
            ("a gap with the events after it", new[] { new[] { Read(0, E(7, 1, 1), E(8, 2, 2)) }, new[] { Read(3, E(8, 2, 5), E(8, 2, 6, true)) }, new[] { Read(0, E(1, 1, 7), E(5, 2, 8), E(5, 2, 9, true)) } }),
            ("two gaps", new[] { new[] { Read(0, E(7, 1, 1)) }, new[] { Read(3, E(8, 3, 5)) }, new[] { Read(3) }, new[] { Read(0, E(1, 2, 7), E(5, 3, 8), E(5, 3, 9, true)) } }),
        })
        {
            var (known, held, story) = Both(updates, updates.Length - 1);
            Require(known == held, $"{what}: the kind known from the start\n{known}learned later\n{held}");
            Require(story.LostEvents == (ulong)updates.SelectMany(u => u).Sum(r => (long)r.Lost), $"{what}: {story.LostEvents} events said to be lost");
        }
    }

    // No memory for a ring's next part, now and then, at random places (only every 2048 events), read in random pieces: each
    // loss is told at its place, once, with the right number in all. Also with threads that take the slot in between.
    public static void NotWritten()
    {
        for (int seed = 0; seed < 300; seed++)
        {
            var r = new Random(seed);
            using var f = new Fixture(ringSize: 8192); // the ring's first lap: 4 parts
            var expected = new SortedDictionary<int, ulong>(); // events written before the loss -> how many were lost
            var said = new SortedDictionary<int, ulong>();
            var order = new List<ulong>();
            uint generation = 1;
            var owners = new List<uint>(); // per event
            void Take(long budget)
            {
                var read = f.Reader.ReadEvents(budget);
                Require(read.Sum(b => b.Events.Length) <= budget, $"trace {seed}: more read than the budget");
                foreach (var b in read)
                {
                    if (b.Lost > 0)
                        said[order.Count] = (said.TryGetValue(order.Count, out ulong n) ? n : 0) + b.Lost;
                    uint owner = b.Generation;
                    foreach (var e in b.Events)
                        if (e.IsNewThread)
                            owner = (uint)e.Object;
                        else
                        {
                            order.Add(e.Tsc);
                            Require(owner == owners[order.Count - 1], $"trace {seed}: event {order.Count} said to be of generation {owner}, not {owners[order.Count - 1]}");
                        }
                }
            }
            int events = r.Next(1, 8000);
            ulong written = 0;
            bool marked = true;
            for (int i = 0; i < events; i++)
            {
                if (written > 0 && r.Next(1000) == 0)
                {
                    // Another thread takes the slot, with its marker; or without: the reader puts one in (it can for one, and
                    // when it read the slot before).
                    bool marker = r.Next(2) == 0;
                    while (!marked || !marker && order.Count == 0) { Take(5000); if (!f.Reader.LeftUnread) break; }
                    f.Publish(++generation, 100 + generation, written);
                    marked = marker;
                    if (marker)
                    {
                        f.Append(new RawEvent { Object = generation, Tsc = (ulong)i });
                        written++;
                    }
                }
                // In the order of the runtime: the place, then the count, then (memory again) the event.
                if (written % 2048 == 0 && r.Next(2) == 0)
                    for (int k = r.Next(1, 4); k > 0; k--)
                    {
                        f.FailedAt(written);
                        expected[i] = (expected.TryGetValue(i, out ulong n) ? n : 0) + 1;
                        if (r.Next(3) == 0) Take(r.Next(1, 5000));
                    }
                f.Append(E(1, 1, (ulong)i + 1));
                owners.Add(generation);
                written++;
                if (r.Next(1500) == 0) Take(r.Next(2, 5000));
            }
            for (int k = 0; k < 20; k++) Take(r.Next(500, 5000));
            while (f.Reader.LeftUnread) Take(5000);
            Require(order.SequenceEqual(Enumerable.Range(1, events).Select(i => (ulong)i)), $"trace {seed}: {order.Count} of {events} events");
            string Text(SortedDictionary<int, ulong> d) => string.Join(", ", d.Select(x => $"{x.Value} before event {x.Key}"));
            // (Two places between two reads: how many of the count at which one is not known.)
            Require(expected.Keys.SequenceEqual(said.Keys) && expected.Values.Aggregate(0UL, (a, b) => a + b) == said.Values.Aggregate(0UL, (a, b) => a + b), $"trace {seed}, {events} events: lost {Text(expected)}; said: {Text(said)}");
        }
    }

    // The place is set before its count (and can be read without it): told at once as one, the rest later; never twice.
    public static void NotWrittenCountedLater()
    {
        using var f = new Fixture(ringSize: 8192);
        for (int i = 0; i < 2048; i++) f.Append(E(1, 1, (ulong)i + 1));
        f.FailedAt(2048, 0);
        var first = f.Reader.ReadEvents();
        Require(first.Count == 2 && first[0].Lost == 0 && first[1].Lost == 1 && first[1].Events.Length == 0, $"{first.Count} batches, {first.Sum(b => (long)b.Lost)} lost");
        f.FailedAt(2048, 1);
        Require(f.Reader.ReadEvents().Count == 0 && !f.Reader.LeftUnread, "the same loss told twice");
        f.FailedAt(2048, 2);
        Require(f.Reader.ReadEvents().Single().Lost == 2, "two more at the same place");
    }

    // What the early muting goes by: the calls of each thread, also when threads end and others take their slots.
    public static void CallsOfShortThreads()
    {
        BlockSnapshot Counts(uint generation, int slots, ulong calls, int[]? unavailable = null) => new(0, (uint)slots, (uint)slots, 0, 0,
            Enumerable.Range(0, slots).Where(s => unavailable?.Contains(s) != true).SelectMany(s => new[] { new SlotEdge(s, 100, new RawEdge { Caller = 1, Callee = 5, Count = calls }), new SlotEdge(s, 100, new RawEdge { Caller = 2, Callee = 5, Count = calls }) }).ToList(),
            Enumerable.Range(0, slots).Where(s => unavailable?.Contains(s) != true).ToDictionary(s => s, s => (100u, generation)), unavailable);
        var start = new DateTime(2026, 1, 1);
        double Rate(Dictionary<ulong, double>? rates) => rates == null ? -1 : rates.TryGetValue(5, out double n) ? n : 0;
        var looks = new CallRates();
        Require(looks.Look(Counts(1, 4, 1000), start) == null, "rates from one look");
        double same = Rate(looks.Look(Counts(1, 4, 1500), start.AddSeconds(1)));
        Require(same == 4 * 2 * 500, $"the same threads: {same} calls/s");
        double next = Rate(looks.Look(Counts(2, 4, 900), start.AddSeconds(2)));
        Require(next == 4 * 2 * 900, $"four new threads in their slots, 900 calls each: {next} calls/s");
        // One can't be read at a look: not its whole count at the next one, if it was never read.
        looks.Look(Counts(2, 4, 900, new[] { 3 }), start.AddSeconds(3));
        double back = Rate(looks.Look(Counts(2, 4, 1000), start.AddSeconds(4)));
        Require(back == 4 * 2 * 100, $"a slot read again: {back} calls/s");
        looks.Restart();
        Require(looks.Look(Counts(2, 4, 1000, new[] { 3 }), start.AddSeconds(5)) == null, "rates from one look after a restart");
        double never = Rate(looks.Look(Counts(2, 4, 1100), start.AddSeconds(6)));
        Require(never == 3 * 2 * 100, $"a slot never read before: {never} calls/s");
        double then = Rate(looks.Look(Counts(2, 4, 1200), start.AddSeconds(7)));
        Require(then == 4 * 2 * 100, $"... and then: {then} calls/s");
    }

    // The copy from the shared memory goes only where there is room for it.
    public static void CopyWithinTheArray()
    {
        using var file = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(null, 4096);
        using var view = RawView.Map(file.SafeMemoryMappedFileHandle, 4096, false);
        var array = new ulong[4];
        Require(view.ReadArray(0, array, 1, 3), "three of four, from the second on");
        foreach (var (index, count) in new[] { (0, 5), (1, 4), (4, 1), (-1, 2), (0, -1), (2, int.MaxValue) })
            try
            {
                view.ReadArray(0, array, index, count);
                throw new InvalidOperationException($"{count} items at {index} copied into an array of 4");
            }
            catch (ArgumentOutOfRangeException)
            {
            }
    }

    // Random calls of a thread, random losses, random reads and updates.
    public static void InHeldEventsRandom()
    {
        for (int seed = 0; seed < 2000; seed++)
        {
            var r = new Random(seed);
            var events = new List<RawEvent>();
            var stack = new List<ulong>();
            ulong t = 1;
            void Enter(ulong f) { stack.Add(f); events.Add(E(f, stack.Count, t++)); }
            void Exit() { events.Add(E(stack[^1], stack.Count, t++, true)); stack.RemoveAt(stack.Count - 1); }
            // Start-up code first: held, its kind is not known. Then the thread's own function, never lost (it names the thread).
            Enter(7);
            for (int i = r.Next(2, 12); i > 0; i--)
                if (stack.Count > 1 && r.Next(2) == 0) Exit(); else if (stack.Count < 4) Enter((ulong)r.Next(7, 10));
            while (stack.Count > 0 && r.Next(3) > 0) Exit();
            int start = events.Count;
            Enter(1);
            int below = stack.Count;
            for (int i = r.Next(5, 30); i > 0; i--)
                if (stack.Count > below && r.Next(2) == 0) Exit(); else if (stack.Count < below + 4) Enter((ulong)r.Next(2, 7));
            var updates = new List<SlotEvents[]>();
            var update = new List<SlotEvents>();
            int named = -1;
            for (int at = 0; at < events.Count;)
            {
                int lose = r.Next(4) == 0 ? r.Next(1, 4) : 0, take = r.Next(0, 6);
                lose = Math.Min(lose, (at <= start ? start : events.Count) - at);
                take = Math.Min(take, events.Count - at - lose);
                update.Add(Read((ulong)lose, events.GetRange(at + lose, take).ToArray()));
                at += lose + take;
                if (r.Next(2) == 0 || at == events.Count)
                {
                    updates.Add(update.ToArray());
                    update.Clear();
                    if (named < 0 && at > start) named = updates.Count - 1;
                }
            }
            updates.Add(Array.Empty<SlotEvents>());
            var (known, held, story) = Both(updates.ToArray(), Math.Min(named, updates.Count - 1));
            Require(known == held && story.HeldEvents == 0, $"trace {seed}: {story.HeldEvents} held; the kind known from the start\n{known}learned later\n{held}" +
                string.Join("\n", updates.Select(u => string.Join(" | ", u.Select(x => $"lost {x.Lost}: {string.Join(" ", x.Events.Select(e => $"{(e.IsExit ? "-" : "+")}{e.Function}@{e.Depth}"))}")))));
        }
    }
}
