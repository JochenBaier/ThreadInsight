// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    /// <summary>
    /// A recording as one lane per thread over time: when it ran calls, when it waited (in what), and
    /// which thread's signal ended a wait (a wake-up). Built once from all of the recording's events,
    /// apart from the model: the replay's pages show one moment, this the whole time.
    /// </summary>
    public sealed class ThreadTimeline
    {
        public sealed class Lane
        {
            public int Index { get; internal set; }
            public uint Thread { get; internal set; }       // 0: not known (a slot's earlier thread)
            public int Slot { get; internal set; }
            public string? Name { get; internal set; }      // its own name (SetThreadDescription)
            public string Entry { get; internal set; } = ""; // the outermost function seen
            public ulong First { get; internal set; }        // its first and last event
            public ulong Last { get; internal set; }
            public bool Ended { get; internal set; }        // another thread took its slot: it ended by Last
            /// <summary>Its waits, in order (none overlap): start (0: began before the recording), end, the OS function.</summary>
            public ulong[] WaitStart { get; internal set; } = Array.Empty<ulong>();
            public ulong[] WaitEnd { get; internal set; } = Array.Empty<ulong>();
            public ulong[] WaitFunction { get; internal set; } = Array.Empty<ulong>();
            /// <summary>Its calls by depth (from its outermost), each row's calls in order. Base: the row
            /// shown when the lane is closed (the first below the calls that ran all the time: its entry).</summary>
            public IReadOnlyList<CallRow> Rows { get; internal set; } = Array.Empty<CallRow>();
            public int Base { get; internal set; }

            /// <summary>Per row the call that ran all the thread's life (its entry, its loop), -1: none.</summary>
            public int[] Cover { get; internal set; } = Array.Empty<int>();

            /// <summary>Its steps for a replay's trail: indexes into the timeline's Steps, in order.</summary>
            public int[] Steps { get; internal set; } = Array.Empty<int>();

            /// <summary>The moments it called something (sorted).</summary>
            public ulong[] Calls { get; internal set; } = Array.Empty<ulong>();

            /// <summary>The wait it is in at a moment (index), -1: none.</summary>
            public int WaitAt(ulong tsc)
            {
                int i = FirstEndingAfter(tsc);
                return i < WaitEnd.Length && WaitStart[i] <= tsc ? i : -1;
            }

            /// <summary>The first wait that ends after a moment (WaitEnd.Length: none).</summary>
            public int FirstEndingAfter(ulong tsc)
            {
                int lo = 0, hi = WaitEnd.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi) / 2;
                    if (WaitEnd[mid] <= tsc)
                        lo = mid + 1;
                    else
                        hi = mid;
                }
                return lo;
            }

            /// <summary>Its calls in [from, to).</summary>
            public int CallsIn(ulong from, ulong to) => LowerBound(Calls, to) - LowerBound(Calls, from);
        }

        /// <summary>The calls at one depth of a thread, in order: start (0: began before the recording), end, function.</summary>
        public sealed class CallRow
        {
            public ulong[] Start { get; internal set; } = Array.Empty<ulong>();
            public ulong[] End { get; internal set; } = Array.Empty<ulong>();
            public ulong[] Function { get; internal set; } = Array.Empty<ulong>();

            /// <summary>The first call that ends after a moment (End.Length: none).</summary>
            public int FirstEndingAfter(ulong tsc)
            {
                int lo = 0, hi = End.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi) / 2;
                    if (End[mid] <= tsc)
                        lo = mid + 1;
                    else
                        hi = mid;
                }
                return lo;
            }

            /// <summary>The first call that starts at or after a moment.</summary>
            public int FirstStartingFrom(ulong tsc) => LowerBound(Start, tsc);
        }

        /// <summary>A signal of one thread (From, at FromTsc) that ended another's wait (To, at ToTsc).</summary>
        public readonly struct Wake
        {
            public Wake(int from, ulong fromTsc, int to, ulong toTsc, ulong function)
            {
                From = from;
                FromTsc = fromTsc;
                To = to;
                ToTsc = toTsc;
                Function = function;
            }

            public int From { get; }
            public ulong FromTsc { get; }
            public int To { get; }
            public ulong ToTsc { get; }
            public ulong Function { get; } // the signal (SetEvent, PostMessage, ...)
        }

        public IReadOnlyList<Lane> Lanes { get; }
        /// <summary>The wake-ups, by the moment the wait ended.</summary>
        public IReadOnlyList<Wake> Wakes { get; }
        public ulong End { get; }

        public enum StepKind { Call, OsCall, Signal, WaitBegin, WaitEnd }

        /// <summary>
        /// A moment a replay's trail can stop at: a thread calls an own function or an OS function,
        /// begins a wait or wakes up. Level: 0 the main ones (own calls not inside another own call,
        /// the thread's entry and loop aside; signals that woke a thread; waits), 1 all own calls,
        /// 2 all OS calls too. Wake: the wake-up a signal caused or that ended the wait (-1: none).
        /// </summary>
        public readonly struct StepEvent
        {
            public StepEvent(ulong tsc, ulong end, int lane, ulong function, StepKind kind, int level, int wake)
            {
                Tsc = tsc;
                End = end;
                Lane = lane;
                Function = function;
                Kind = kind;
                Level = level;
                Wake = wake;
            }

            public ulong Tsc { get; }
            public ulong End { get; }      // the call's or wait's end
            public int Lane { get; }
            public ulong Function { get; }
            public StepKind Kind { get; }
            public int Level { get; }
            public int Wake { get; }
        }

        /// <summary>All threads' steps in order of time; each lane's are Lane.Steps (indexes into this).</summary>
        public IReadOnlyList<StepEvent> Steps { get; private set; } = Array.Empty<StepEvent>();

        /// <summary>The first step after a moment at a level of detail (in a lane, or -1: of any thread); -1: none.</summary>
        public int NextStep(ulong after, int level, int lane = -1)
        {
            if (lane >= 0)
            {
                var own = Lanes[lane].Steps;
                int lo = 0, hi = own.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi) / 2;
                    if (Steps[own[mid]].Tsc <= after)
                        lo = mid + 1;
                    else
                        hi = mid;
                }
                for (; lo < own.Length; lo++)
                    if (Steps[own[lo]].Level <= level)
                        return own[lo];
                return -1;
            }
            int a = 0, b = Steps.Count;
            while (a < b)
            {
                int mid = (a + b) / 2;
                if (Steps[mid].Tsc <= after)
                    a = mid + 1;
                else
                    b = mid;
            }
            for (; a < Steps.Count; a++)
                if (Steps[a].Level <= level)
                    return a;
            return -1;
        }

        /// <summary>When the program's main function was entered (0: not in the recording).</summary>
        public ulong MainStart { get; private set; }

        Func<ulong, bool> _own = f => true;
        IReadOnlyDictionary<ulong, (OsKind Kind, string Name)> _apis = new Dictionary<ulong, (OsKind, string)>();

        /// <summary>
        /// The call a thread is in at a moment that a step out of the call begun there leaves: the
        /// nearest own or OS call around it (not library code, not a call that runs all the thread's
        /// life: its entry, its loop). Its end; null: there is none.
        /// </summary>
        public ulong? EnclosingEnd(int lane, ulong tsc)
        {
            var l = Lanes[lane];
            for (int r = l.Rows.Count - 1; r >= 0; r--)
            {
                var row = l.Rows[r];
                int i = row.FirstEndingAfter(tsc);
                if (i >= row.End.Length || row.Start[i] >= tsc)
                    continue; // none around it here (a call that begins at the moment is the one stepped out of)
                if (i == l.Cover[r])
                    return null; // the thread's loop: nothing to step out to
                if (_apis.ContainsKey(row.Function[i]) || _own(row.Function[i]))
                    return row.End[i];
            }
            return null;
        }

        // The steps from the lanes' calls and waits. own: a function of the program (not library code).
        void BuildSteps(Func<ulong, bool> own, IReadOnlyDictionary<ulong, (OsKind Kind, string Name)> apis, double tscPerSecond)
        {
            _own = own;
            _apis = apis;
            var steps = new List<StepEvent>();
            var signalWake = new Dictionary<(int, ulong), int>();
            var endWake = new Dictionary<(int, ulong), int>();
            for (int i = 0; i < Wakes.Count; i++)
            {
                signalWake[(Wakes[i].From, Wakes[i].FromTsc)] = i;
                endWake[(Wakes[i].To, Wakes[i].ToTsc)] = i;
            }
            ulong counted = (ulong)(tscPerSecond * 100e-6); // a wait from 100 µs on: shorter, the thread goes on at once
            foreach (var lane in Lanes)
            {
                ulong life0 = lane.First, life1 = lane.Ended ? lane.Last : End;
                // Per row the call that ran all the thread's life (its entry, a loop): not a call to stop at inside.
                var cover = new int[lane.Rows.Count];
                for (int r = 0; r < lane.Rows.Count; r++)
                {
                    cover[r] = -1;
                    var row = lane.Rows[r];
                    for (int k = 0; k < row.End.Length; k++)
                        if (row.End[k] - Math.Min(row.End[k], row.Start[k] == 0 ? life0 : row.Start[k]) >= 0.9 * (life1 - Math.Min(life1, life0)))
                            cover[r] = k;
                }
                lane.Cover = cover;
                for (int r = 0; r < lane.Rows.Count; r++)
                {
                    var row = lane.Rows[r];
                    for (int k = 0; k < row.End.Length; k++)
                    {
                        ulong start = row.Start[k], function = row.Function[k];
                        if (start == 0)
                            continue;
                        if (apis.TryGetValue(function, out var api))
                        {
                            if (OsKinds.IsWait(api.Kind) && api.Kind != OsKind.Connect && lane.WaitAt(start) is int w && w >= 0 && lane.WaitStart[w] == start)
                                continue; // a wait of the lane: below
                            bool woke = (api.Kind == OsKind.Signal || api.Kind == OsKind.Write) && signalWake.ContainsKey((lane.Index, start));
                            steps.Add(new StepEvent(start, row.End[k], lane.Index, function, woke ? StepKind.Signal : StepKind.OsCall,
                                woke ? 0 : 2, woke ? signalWake[(lane.Index, start)] : -1));
                            continue;
                        }
                        if (!own(function))
                            continue;
                        // Inside another own call (one that did not run all its life)?
                        int level = 0;
                        for (int j = 0; j < r && level == 0; j++)
                        {
                            var above = lane.Rows[j];
                            int a = above.FirstEndingAfter(start);
                            if (a < above.End.Length && above.Start[a] <= start && a != cover[j] && !apis.ContainsKey(above.Function[a]) && own(above.Function[a]))
                                level = 1;
                        }
                        steps.Add(new StepEvent(start, row.End[k], lane.Index, function, StepKind.Call, level, -1));
                    }
                }
                for (int w = 0; w < lane.WaitEnd.Length; w++)
                {
                    ulong start = lane.WaitStart[w], end = lane.WaitEnd[w];
                    bool open = end >= life1; // still in it at the end
                    if (start != 0 && !open && end - start < counted)
                    {
                        steps.Add(new StepEvent(start, end, lane.Index, lane.WaitFunction[w], StepKind.OsCall, 2, -1));
                        continue;
                    }
                    if (start != 0)
                        steps.Add(new StepEvent(start, end, lane.Index, lane.WaitFunction[w], StepKind.WaitBegin, 0, -1));
                    if (!open)
                        steps.Add(new StepEvent(end, end, lane.Index, lane.WaitFunction[w], StepKind.WaitEnd, 0, endWake.TryGetValue((lane.Index, end), out int by) ? by : -1));
                }
            }
            steps.Sort((x, y) => x.Tsc != y.Tsc ? x.Tsc.CompareTo(y.Tsc) : x.Lane.CompareTo(y.Lane));
            Steps = steps;
            var perLane = Lanes.Select(_ => new List<int>()).ToList();
            for (int i = 0; i < steps.Count; i++)
                perLane[steps[i].Lane].Add(i);
            foreach (var lane in Lanes)
                lane.Steps = perLane[lane.Index].ToArray();
        }

        ThreadTimeline(List<Lane> lanes, List<Wake> wakes, ulong end)
        {
            Lanes = lanes;
            Wakes = wakes;
            End = end;
        }

        internal static int LowerBound(ulong[] list, ulong value)
        {
            int lo = 0, hi = list.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (list[mid] < value)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        /// <summary>The first wake-up whose wait ended at or after a moment.</summary>
        public int FirstWakeFrom(ulong tsc)
        {
            int lo = 0, hi = Wakes.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (Wakes[mid].ToTsc < tsc)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }

        sealed class Building
        {
            public readonly Lane Lane = new Lane();
            public readonly List<ulong> Calls = new List<ulong>();
            public readonly List<(ulong Start, ulong End, ulong Function, ulong Object, OsKind Kind)> Waits = new List<(ulong, ulong, ulong, ulong, OsKind)>();
            public (ulong Start, ulong Function, ulong Object, OsKind Kind, int Depth)? Open; // the wait it is in
            public int EntryDepth = int.MaxValue;
            public readonly HashSet<ulong> Reads = new HashSet<ulong>(); // socket-pair ends it reads from
            public readonly List<(ulong Start, ulong Function, int Depth)> Frames = new List<(ulong, ulong, int)>(); // its calls running
            public readonly List<(ulong Start, ulong End, ulong Function, int Depth)> Done = new List<(ulong, ulong, ulong, int)>();
            // Events were lost: what ran or waited before is cut at the last event before them (how long it went on is not
            // known), and a call whose start is not seen after them is drawn from the first event after them. A wait cut
            // there (its start) was not seen ending: nothing woke it on this page.
            public bool InGap;
            public ulong GapEnd;
            public readonly HashSet<ulong> Cut = new HashSet<ulong>();
            // Its last signal in the page's list: dropped again if its exit says it failed (RawEvent.Failed).
            public (ulong Object, ulong Tsc)? LastSignal;

            public void CutAtGap()
            {
                LastSignal = null; // its exit may have been lost with it
                ulong last = Lane.Last;
                foreach (var f in Frames)
                    Done.Add((f.Start, last, f.Function, f.Depth));
                Frames.Clear();
                if (Open is var (start, function, obj, kind, _))
                {
                    Waits.Add((start, last, function, obj, kind));
                    Cut.Add(start);
                    Open = null;
                }
                InGap = true;
            }
        }

        /// <summary>
        /// The lanes from the events, slot batch by slot batch in the order read.
        /// apis: the hooked OS functions; name: a function's name; threadName: a thread's own name.
        /// </summary>
        internal static ThreadTimeline Build(IEnumerable<SlotEvents> batches, IReadOnlyDictionary<ulong, (OsKind Kind, string Name)> apis,
            Func<ulong, string> name, Func<uint, string?> threadName, ulong end, double tscPerSecond, IEnumerable<(ulong Time, int Slot)> gone,
            Func<ulong, bool>? own = null, Func<ulong, bool>? isMain = null, IReadOnlyDictionary<ulong, ulong>? socketPairs = null)
        {
            var all = new List<Building>();
            ulong mainStart = 0;
            var current = new Dictionary<int, Building>(); // per slot: its thread now
            // Signals per object, posts (to a thread, 0: not known): (tsc, building).
            var signals = new Dictionary<ulong, List<(ulong Tsc, Building By, ulong Function)>>();
            var posts = new List<(ulong Tsc, Building By, uint To, ulong Function)>();

            Building NewLane(int slot, uint thread)
            {
                if (current.TryGetValue(slot, out var before))
                    before.Lane.Ended = true;
                var b = new Building();
                b.Lane.Slot = slot;
                b.Lane.Thread = thread;
                all.Add(b);
                current[slot] = b;
                return b;
            }

            foreach (var batch in batches)
            {
                int markers = batch.Events.Count(e => e.IsNewThread);
                current.TryGetValue(batch.Slot, out var lane);
                // Before a marker: the slot's thread so far (another one than the batch's, if there are markers).
                if (lane == null)
                    lane = NewLane(batch.Slot, markers == 0 ? batch.ThreadId : 0);
                else if (markers == 0 && lane.Lane.Thread != batch.ThreadId && batch.ThreadId != 0)
                {
                    if (lane.Lane.Thread == 0 && lane.Calls.Count == 0)
                        lane.Lane.Thread = batch.ThreadId;
                    else
                        lane = NewLane(batch.Slot, batch.ThreadId); // the slot taken by another thread (no marker: an older runtime)
                }
                // Events lost before the batch: the frames and the wait before them did not go on unseen to the next events
                // (a Sleep drawn across the gap, over a call after it).
                if (batch.Lost > 0 && lane.Lane.First != 0)
                    lane.CutAtGap();
                int seen = 0;
                foreach (var e in batch.Events)
                {
                    if (e.IsNewThread)
                    {
                        seen++;
                        lane = NewLane(batch.Slot, seen == markers ? batch.ThreadId : 0);
                        continue;
                    }
                    var l = lane.Lane;
                    if (lane.InGap)
                    {
                        lane.InGap = false;
                        lane.GapEnd = e.Tsc;
                    }
                    if (l.First == 0)
                        l.First = e.Tsc;
                    l.Last = Math.Max(l.Last, e.Tsc);
                    apis.TryGetValue(e.Function, out var api);
                    if (!e.IsExit)
                    {
                        lane.Calls.Add(e.Tsc);
                        lane.Frames.Add((e.Tsc, e.Function, e.Depth));
                        if (isMain != null && (mainStart == 0 || e.Tsc < mainStart) && isMain(e.Function))
                            mainStart = e.Tsc;
                        if (e.Depth < lane.EntryDepth)
                        {
                            lane.EntryDepth = e.Depth;
                            l.Entry = name(e.Function);
                        }
                        if (api.Kind == OsKind.Read && socketPairs != null && socketPairs.ContainsKey(e.Object))
                            lane.Reads.Add(e.Object); // a wake-up channel it listens on (below: a wait on a port is ended by a write to it)
                        if (api.Kind == OsKind.Signal)
                        {
                            if (api.Name.StartsWith("PostMessage", StringComparison.Ordinal) || api.Name.StartsWith("PostThreadMessage", StringComparison.Ordinal))
                                posts.Add((e.Tsc, lane, api.Name.StartsWith("PostThreadMessage", StringComparison.Ordinal) ? (uint)e.Object : 0, e.Function));
                            else if (api.Name == "QueueUserAPC")
                            {
                                // Its object is the APC's token, not a handle: no wait on an object is ended by it (APC wakes are not
                                // shown on this page yet).
                            }
                            else
                            {
                                if (!signals.TryGetValue(e.Object, out var list))
                                    signals[e.Object] = list = new List<(ulong, Building, ulong)>();
                                list.Add((e.Tsc, lane, e.Function));
                                lane.LastSignal = (e.Object, e.Tsc);
                            }
                        }
                        else if (api.Kind == OsKind.Write && socketPairs != null && socketPairs.TryGetValue(e.Object, out ulong peer))
                        {
                            // A write on a socket whose peer is in this process: it wakes whoever waits on the peer.
                            if (!signals.TryGetValue(peer, out var list))
                                signals[peer] = list = new List<(ulong, Building, ulong)>();
                            list.Add((e.Tsc, lane, e.Function));
                        }
                        else if (OsKinds.IsWait(api.Kind) && api.Kind != OsKind.Connect && lane.Open == null)
                            lane.Open = (e.Tsc, e.Function, e.Object, api.Kind, e.Depth);
                        continue;
                    }
                    if (e.IsWaitedObject)
                        continue;
                    // A signal that failed (SignalObjectAndWait: the signal part before it): it ended no wait.
                    if (e.Failed && lane.LastSignal is var (failedObject, failedTsc) && signals.TryGetValue(failedObject, out var failedList))
                        failedList.RemoveAll(s => s.Tsc == failedTsc && s.By == lane);
                    if (e.Failed)
                        lane.LastSignal = null;
                    // An exit: its call ends (calls deeper than it returned unseen: with it); one whose
                    // start was not seen began before the recording.
                    while (lane.Frames.Count > 0 && lane.Frames[lane.Frames.Count - 1].Depth > e.Depth)
                    {
                        var f = lane.Frames[lane.Frames.Count - 1];
                        lane.Frames.RemoveAt(lane.Frames.Count - 1);
                        lane.Done.Add((f.Start, e.Tsc, f.Function, f.Depth));
                    }
                    if (lane.Frames.Count > 0 && lane.Frames[lane.Frames.Count - 1].Depth == e.Depth)
                    {
                        var f = lane.Frames[lane.Frames.Count - 1];
                        lane.Frames.RemoveAt(lane.Frames.Count - 1);
                        lane.Done.Add((f.Start, e.Tsc, f.Function, f.Depth));
                    }
                    else
                        lane.Done.Add((lane.GapEnd, e.Tsc, e.Function, e.Depth)); // 0: began before the recording
                    // The wait ends (or the frames below it returned: it ended unseen).
                    if (lane.Open is var (start, function, obj, kind, depth) && e.Depth <= depth)
                    {
                        lane.Waits.Add((start, e.Tsc, function, obj, kind));
                        lane.Open = null;
                    }
                    else if (lane.Open == null && OsKinds.IsWait(api.Kind) && api.Kind != OsKind.Connect && l.First == e.Tsc)
                        lane.Waits.Add((0, e.Tsc, e.Function, e.Object, api.Kind)); // its first event: in it since before the recording
                }
            }

            // Threads gone by an update (its slot's thread id 0 then): ended with their last event.
            foreach (var (time, slot) in gone)
                foreach (var b in all)
                    if (b.Lane.Slot == slot && !b.Lane.Ended && b.Lane.First != 0 && b.Lane.First <= time)
                        b.Lane.Ended = true;

            // Waits still open: to the thread's end (another took its slot), else to the recording's.
            foreach (var b in all)
                if (b.Open is var (start, function, obj, kind, _))
                    b.Waits.Add((start, b.Lane.Ended ? b.Lane.Last : end, function, obj, kind));
            // Calls still running: likewise.
            foreach (var b in all)
                foreach (var f in b.Frames)
                    b.Done.Add((f.Start, b.Lane.Ended ? b.Lane.Last : end, f.Function, f.Depth));

            var lanes = all.Where(b => b.Calls.Count > 0 || b.Waits.Count > 0)
                .OrderBy(b => b.Lane.First == 0 ? ulong.MaxValue : b.Lane.First).ThenBy(b => b.Lane.Thread).ToList();
            for (int i = 0; i < lanes.Count; i++)
            {
                var l = lanes[i].Lane;
                l.Index = i;
                lanes[i].Calls.Sort();
                l.Calls = lanes[i].Calls.ToArray();
                var waits = lanes[i].Waits.OrderBy(w => w.End).ToList();
                l.WaitStart = waits.Select(w => w.Start).ToArray();
                l.WaitEnd = waits.Select(w => w.End).ToArray();
                l.WaitFunction = waits.Select(w => w.Function).ToArray();
                l.Name = l.Thread != 0 ? threadName(l.Thread) : null;
                var done = lanes[i].Done;
                if (done.Count > 0)
                {
                    int min = done.Min(d => d.Depth), max = done.Max(d => d.Depth);
                    var rows = new List<CallRow>();
                    foreach (var g in Enumerable.Range(min, max - min + 1).Select(d => done.Where(c => c.Depth == d).OrderBy(c => c.End).ToList()))
                        rows.Add(new CallRow { Start = g.Select(c => c.Start).ToArray(), End = g.Select(c => c.End).ToArray(), Function = g.Select(c => c.Function).ToArray() });
                    l.Rows = rows;
                    // Closed: the row below the calls that ran all its life (its entry, main, a loop),
                    // as long as the next row has calls in it (not only start code before it).
                    ulong life0 = done.Min(c => c.Start == 0 ? l.First : c.Start), life1 = done.Max(c => c.End);
                    int b = 0;
                    while (b + 1 < rows.Count)
                    {
                        var row = rows[b];
                        int longest = -1;
                        for (int k = 0; k < row.End.Length; k++)
                            if (longest < 0 || row.End[k] - Math.Min(row.End[k], row.Start[k] == 0 ? life0 : row.Start[k]) >
                                row.End[longest] - Math.Min(row.End[longest], row.Start[longest] == 0 ? life0 : row.Start[longest]))
                                longest = k;
                        if (longest < 0)
                            break;
                        ulong c0 = row.Start[longest] == 0 ? life0 : row.Start[longest], c1 = row.End[longest];
                        if ((c1 - c0) < 0.9 * (life1 - life0))
                            break;
                        var next = rows[b + 1];
                        if (!Enumerable.Range(0, next.End.Length).Any(k => next.End[k] > c0 && (next.Start[k] == 0 ? life0 : next.Start[k]) >= c0 && next.End[k] <= c1))
                            break;
                        b++;
                    }
                    l.Base = b;
                }
            }

            // Who ended each wait: the last signal of another thread on what it waited on, during the
            // wait (as the model links them); a message: the last post to this thread (or not known to whom).
            foreach (var list in signals.Values)
                list.Sort((a, c) => a.Tsc.CompareTo(c.Tsc));
            posts.Sort((a, c) => a.Tsc.CompareTo(c.Tsc));
            var wakes = new List<Wake>();
            foreach (var b in lanes)
                foreach (var w in b.Waits)
                {
                    if (b.Open != null && w.Start == b.Open.Value.Start || b.Cut.Contains(w.Start))
                        continue; // still waiting at its end, or cut by lost events: nothing seen woke it
                    ulong from = w.Start != 0 ? w.Start : w.End - Math.Min(w.End, (ulong)tscPerSecond);
                    (ulong Tsc, Building? By, ulong Function) found = default;
                    if (w.Kind == OsKind.Message)
                    {
                        for (int i = posts.Count - 1; i >= 0; i--)
                        {
                            var p = posts[i];
                            if (p.Tsc > w.End)
                                continue;
                            if (p.Tsc < from)
                                break;
                            if (p.By != b && (p.To == 0 || b.Lane.Thread == 0 || p.To == b.Lane.Thread))
                            {
                                found = (p.Tsc, p.By, p.Function);
                                break;
                            }
                        }
                    }
                    else if (w.Object != 0 && signals.TryGetValue(w.Object, out var list))
                    {
                        int i = UpperBound(list, w.End) - 1;
                        for (; i >= 0 && list[i].Tsc >= from; i--)
                            if (list[i].By != b)
                            {
                                found = list[i];
                                break;
                            }
                    }
                    else if (w.Kind == OsKind.Poll && w.Object != 0 && socketPairs != null && !socketPairs.ContainsKey(w.Object) && b.Reads.Count > 0)
                    {
                        // A wait on a port (wepoll's epoll): ended by a write to a pair the thread reads.
                        foreach (ulong read in b.Reads)
                            if (signals.TryGetValue(read, out var pair))
                            {
                                for (int i = UpperBound(pair, w.End) - 1; i >= 0 && pair[i].Tsc >= from; i--)
                                    if (pair[i].By != b)
                                    {
                                        if (found.By == null || pair[i].Tsc > found.Tsc)
                                            found = pair[i];
                                        break;
                                    }
                            }
                    }
                    if (found.By != null && lanes.Contains(found.By))
                        wakes.Add(new Wake(found.By.Lane.Index, found.Tsc, b.Lane.Index, w.End, found.Function));
                }
            wakes.Sort((a, c) => a.ToTsc.CompareTo(c.ToTsc));
            var timeline = new ThreadTimeline(lanes.Select(b => b.Lane).ToList(), wakes, end);
            timeline.MainStart = mainStart;
            timeline.BuildSteps(own ?? (f => true), apis, tscPerSecond);
            return timeline;
        }

        static int UpperBound(List<(ulong Tsc, Building By, ulong Function)> list, ulong tsc)
        {
            int lo = 0, hi = list.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (list[mid].Tsc <= tsc)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }
    }
}
