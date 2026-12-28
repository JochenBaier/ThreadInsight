// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace ThreadInsight.Core
{
    public sealed partial class CallTreeNode
    {
        /// <summary>A copy whose fields the reuse sets anew (the published one never changes: Freeze, the window).</summary>
        internal CallTreeNode Copy() => (CallTreeNode)MemberwiseClone();
    }

    public sealed partial class FunctionInfo
    {
        // Names changed after they were given (a function told apart from another of its name, resolved later): the
        // call trees made with the old names are built again (TreeReuse).
        static long s_revision;
        internal static long Revision => Interlocked.Read(ref s_revision);
        internal static void Changed() => Interlocked.Increment(ref s_revision);
    }

    /// <summary>
    /// A thread kind's page tree is built again only when something it shows changed: MariaDB's main
    /// thread, its start-up code (60,000 nodes), idle since the start, took 64 % of the page's time. A kind changes
    /// with its events (and the wait links set on them); what else its tree read (names, muted functions, the pair
    /// table, the recording depth, thread kinds, endpoints, the not-recorded rows' budget) is kept with it and compared
    /// before reuse. Reused, it is copied, and the values that change with time alone (since when, busy and time
    /// shares) are computed again from its nodes, as in Snapshot: crediting running calls changes only those.
    /// The pair table's calls of the rows not recorded are those of all threads: they grow with any other thread's. The rows are the
    /// same, they get the counts of now (NewCounts); built again for them, MariaDB's main thread took 70 % of an idle server's updates.
    /// THREADINSIGHT_VERIFY_REUSE: each reused tree is also built again and compared (mismatches in %TEMP%\threadinsight-reuse.log).
    /// </summary>
    internal sealed partial class StoryBuilder
    {
        // THREADINSIGHT_PERF_DETAIL: the parts of an event's work, summed over a batch (a timer per event: tens of ns each).
        readonly long[] _evTicks = new long[13];
        readonly long[] _evCounts = new long[7];

        static readonly string[] EventParts =
        {
            "event: wait classification", "event: enter (all)", "event: exit (all)", "event: enter: tree and thread nodes",
            "event: enter: counts and endpoints", "event: enter: calls in order, rounds", "event: enter: next call",
            "event: enter: frame", "event: exit: calls of one (loops, shares)", "event: exit: times and credit",
            "event: enter: callers not seen (guessed)", "events: who ended the waits (Wakes.cs)", "event: bookkeeping (contributors, counts)",
        };
        void FlushEventTimers()
        {
            if (!Perf.Detail)
                return;
            for (int i = 0; i < _evTicks.Length; i++)
            {
                Perf.AddDetail(EventParts[i], _evTicks[i]);
                _evTicks[i] = 0;
            }
            Perf.CountDetail("event: enter with callers not seen", _evCounts[0]);
            Perf.CountDetail("event: exit: calls of one: calls", _evCounts[1]);
            Perf.CountDetail("event: exit: calls of one: their calls", _evCounts[2]);
            Perf.CountDetail("event: lookups: KnownCall (enter, guessed frame on top; not kept)", _evCounts[3]);
            Perf.CountDetail("event: lookups: CallerOf (guessing callers)", _evCounts[4]);
            Perf.CountDetail("event: lookups: _byCall (KnownCallers; not kept)", _evCounts[5]);
            Perf.CountDetail("event: lookups: KnownCallers candidates walked", _evCounts[6]);
            Array.Clear(_evCounts, 0, _evCounts.Length);
        }

        // Per kind: changed by its events and wake links (Touch).
        readonly Dictionary<string, long> _kindRevision = new Dictionary<string, long>(StringComparer.Ordinal);
        void Touch(string kind) => _kindRevision[kind] = RevisionOf(kind) + 1;
        long RevisionOf(string kind) => _kindRevision.TryGetValue(kind, out long r) ? r : 0;

        // What a kind's tree read from outside its own nodes, with what it got.
        sealed class KindInputs
        {
            public readonly Dictionary<ulong, bool> Muted = new Dictionary<ulong, bool>();
            public readonly Dictionary<ulong, bool> PairHas = new Dictionary<ulong, bool>();
            public readonly Dictionary<ulong, List<(ulong Callee, long Count)>?> PairCallees = new Dictionary<ulong, List<(ulong, long)>?>();
            public readonly Dictionary<(ulong Caller, ulong Callee), long> AllRecorded = new Dictionary<(ulong, ulong), long>(); // no row: the table has no more calls than these
            public readonly Dictionary<ulong, int> CalleeOrder = new Dictionary<ulong, int>(); // how many callees it had
            public readonly Dictionary<ulong, List<ulong>?> MutedCallees = new Dictionary<ulong, List<ulong>?>();
            public readonly Dictionary<(ulong Caller, ulong Callee), (ulong Count, ulong Ticks)> Pairs = new Dictionary<(ulong, ulong), (ulong, ulong)>();
            public readonly Dictionary<(int Slot, uint Generation), string?> ThreadKinds = new Dictionary<(int, uint), string?>();
            public readonly Dictionary<ulong, string?> Endpoints = new Dictionary<ulong, string?>();
            public bool? PairCalleesEmpty;
        }

        sealed class KindTree
        {
            public CallTreeNode Root = new CallTreeNode();                 // as built (published once, never changed)
            public Dictionary<CallTreeNode, TreeNode> Sources = new Dictionary<CallTreeNode, TreeNode>(); // its nodes' own (for the time values)
            public TreeNode? TreeRoot, Entry;
            public long Revision, Functions;
            public int RecordDepth, MinRecordDepth, DepthChanges;
            public int BudgetIn, BudgetUsed;                               // the not-recorded rows' budget when built, and what it took
            public bool SharedMuted;                                       // built with the muted calls shared out (SharesMutedCalls)
            public KindInputs Inputs = new KindInputs();
        }
        readonly Dictionary<string, KindTree> _kindTrees = new Dictionary<string, KindTree>(StringComparer.Ordinal);
        KindInputs? _inputs;                                // while a kind's tree is built
        Dictionary<CallTreeNode, TreeNode>? _sources;

        internal long TreesReused { get; private set; } // for tests

        static readonly bool VerifyReuse = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("THREADINSIGHT_VERIFY_REUSE"));

        // A muted call at its place (its caller's node and the function: its node if it has one; a row of the muted functions
        // its caller calls if not).
        sealed class MutedPlace
        {
            public long Share;       // its share of the pair's calls not recorded (its row shows its calls recorded and that)
            public ulong AnchorTsc;  // the recorded call it is made in, when the pair's calls were last handed out: its last event
            public long AnchorCount; // ... and its calls
            public ulong GrewAt;     // when its share last grew (0: not seen growing)
            public long Counted;     // its calls recorded that the pair tables counted (made before they were read), as last seen
            public double Calls10;   // its share's growth of about the last 10 s, faded to GrewAt
        }
        readonly Dictionary<(int Caller, ulong Callee), MutedPlace> _mutedPlaces = new Dictionary<(int, ulong), MutedPlace>();
        // Per tree (kind, or a thread's slot) and caller → callee: the pair's calls not recorded handed out to its places (the
        // sum of their shares).
        readonly Dictionary<(string Scope, ulong Caller, ulong Callee), long> _mutedPairShared = new Dictionary<(string, ulong, ulong), long>();

        static string MutedScope(TreeNode n, FunctionTotals totals) => totals.Slot >= 0 ? "#" + totals.Slot : n.Kind;

        // A tree forgotten (a thread's slot taken by the next thread, a kind's passing name): its muted bookkeeping with it.
        // Kept by slot number, the next thread in the slot went on from the old one's pair counts: its own 200 shown as 101.
        void ForgetMuted(string scope, TreeNode root)
        {
            foreach (var key in _mutedPairShared.Keys.Where(k => k.Scope == scope).ToList())
                _mutedPairShared.Remove(key);
            if (_mutedPlaces.Count == 0)
                return;
            var ids = new HashSet<int>();
            var stack = new Stack<TreeNode>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                ids.Add(n.Id);
                foreach (var c in n.Children)
                    stack.Push(c);
            }
            foreach (var key in _mutedPlaces.Keys.Where(k => ids.Contains(k.Caller)).ToList())
                _mutedPlaces.Remove(key);
        }

        // A whole number of calls split by weights, all of it and no more: the floors, then the calls left over one each to
        // the largest remainders. Each share rounded on its own, five places of 1 each took 9 of 8 (the last one's negative
        // rest dropped).
        internal static long[] Split(long total, IReadOnlyList<double> weights)
        {
            var parts = new long[weights.Count];
            if (total <= 0 || weights.Count == 0)
                return parts;
            double sum = weights.Sum();
            if (sum <= 0)
            {
                weights = weights.Select(_ => 1.0).ToList();
                sum = weights.Count;
            }
            var rest = new (double Left, int Index)[weights.Count];
            long given = 0;
            for (int i = 0; i < weights.Count; i++)
            {
                double exact = total * (weights[i] / sum);
                parts[i] = (long)Math.Floor(exact);
                given += parts[i];
                rest[i] = (exact - parts[i], i);
            }
            foreach (var r in rest.OrderByDescending(r => r.Left).ThenBy(r => r.Index).Take((int)Math.Min(total - given, weights.Count)))
                parts[r.Index]++;
            return parts;
        }

        // The recorded call a muted call is made in: its caller or the nearest above it not muted (null: none, the root).
        TreeNode? MutedAnchor(TreeNode caller)
        {
            for (var a = caller; a != null; a = a.Parent)
                if (a.Function == 0 || !MutedInput(a.Function))
                    return a.Function == 0 ? null : a;
            return null;
        }

        (ulong Count, ulong Ticks) MutedPair(TreeNode caller, ulong callee, FunctionTotals totals) =>
            totals.Slot >= 0 && SlotPairOf != null ? SlotPairOf(totals.Slot, caller.Function, callee) : PairInput(caller.Kind, caller.Function, callee);
        (ulong Count, ulong Ticks) MutedPair(TreeNode n, FunctionTotals totals) => MutedPair(n.Parent!, n.Function, totals);

        // A muted call's share of its pair's calls by the calls recorded at each place before it was muted (see Snapshot).
        static long MutedShare(TreeNode n, ulong pairCount, FunctionTotals totals)
        {
            long share = (long)pairCount;
            long here = n.Count, all = totals.Of(n.Parent!.Function, n.Function);
            if (all <= 0)
                (here, all) = (n.Parent.Count, totals.Of(0, n.Parent.Function));
            if (all > here)
                share = (long)Math.Round(pairCount * (here / (double)all));
            long below = n.Children.Count > 0 ? n.Children.Max(c => c.Count) : 0;
            return Math.Max(share, Math.Max(n.Count, below));
        }

        // The runtime counts a muted call per caller → callee in the whole kind (or thread), not per place. Its calls were
        // split among the places by the calls recorded at each before it was muted, at every update: a place called once
        // at a thread's start (recorded there) got all of them, minutes after its calls had ended, and the thread's loop,
        // where they were made, none ("x0"; F22 called once 4 min ago, its F29 counting up). Now that split
        // only the first time a pair is seen; after that what the pair grew by goes to the places whose recorded call (the
        // nearest caller not muted) ran since the last update, by how often it was called (no more for a place whose calls
        // ended; none at all when none ran: the calls were made where the tree has no place for them). The places: muted
        // calls in the tree (recorded before they were muted), and the muted functions a call makes that it has no node
        // for (muted before it called them: "x0", the loop's calls were there).
        // What is shared is the pair's calls not recorded (its count less the calls recorded at its places): a place shows
        // its calls recorded and its share. A place's calls recorded and its share of the pair's whole count were added
        // (the pair counts the recorded calls too), and a place's recorded calls were taken as the most of its callees'
        // (cc_alpha calls cc_util 7 times: x1,693 for 1,500 calls; check\callcounts). One place: the pair's count.
        void ShareMuted(TreeNode root, FunctionTotals totals, ulong now)
        {
            if (PairOf == null || !SharesMutedCalls)
                return;
            Dictionary<(ulong, ulong), List<(TreeNode Caller, TreeNode? Node, ulong Callee)>>? places = null;
            void Add(TreeNode caller, TreeNode? node, ulong callee)
            {
                places ??= new Dictionary<(ulong, ulong), List<(TreeNode, TreeNode?, ulong)>>();
                var key = (caller.Function, callee);
                if (!places.TryGetValue(key, out var list))
                    places[key] = list = new List<(TreeNode, TreeNode?, ulong)>();
                list.Add((caller, node, callee));
            }
            var stack = new Stack<TreeNode>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n.Function != 0 && MutedCalleesInput(n.Function) is List<ulong> muted)
                    foreach (var m in muted)
                        if (n.Child(m) == null)
                            Add(n, null, m);
                foreach (var c in n.Children)
                {
                    if (n.Function != 0 && c.Function != 0 && MutedInput(c.Function))
                        Add(n, c, c.Function);
                    if (!IsGone(c)) // a renamed thread's calls: nothing is called there any more
                        stack.Push(c);
                }
            }
            if (places == null)
                return;
            var many = places.Where(kv => kv.Value.Count > MaxPlacesShown).Select(kv => kv.Key).ToList(); // before the limit
            var leftOut = LimitPlaces(places);
            ShareMuted(root, places, leftOut, totals, now);
            foreach (var key in many)
                if (places[key].Any(p => MutedCountAt(p.Caller, p.Callee, p.Node) > 0) || leftOut.TryGetValue(key, out var others) && others.Any(p => p.Share > 0))
                    totals.MadeElsewhere.Add(key);
        }

        // A pair of up to this many places keeps its rows without calls ("x0": which place made the calls is a guess).
        const int MaxPlacesShown = 20;

        // Which of hundreds of places without a recorded call of it made a pair's calls is a guess: only those running or run last
        // get a share, and are kept (a helper called at 3,900 places with 481 muted callees: 2 million of them, 3 GB, 8 s).
        // Returns the places left out that have a share from before: still shown, and given back when it was too much.
        const int MaxPlacesUnseen = 200;
        Dictionary<(ulong, ulong), List<MutedPlace>> LimitPlaces(Dictionary<(ulong, ulong), List<(TreeNode Caller, TreeNode? Node, ulong Callee)>> places)
        {
            var leftOut = new Dictionary<(ulong, ulong), List<MutedPlace>>();
            Dictionary<TreeNode, (bool Running, ulong LastTsc)>? ran = null;
            (bool Running, ulong LastTsc) Ran(TreeNode caller)
            {
                ran ??= new Dictionary<TreeNode, (bool, ulong)>();
                if (!ran.TryGetValue(caller, out var at))
                {
                    var anchor = MutedAnchor(caller);
                    ran[caller] = at = anchor == null ? (true, 0) : (anchor.Count > anchor.Completed, anchor.LastTsc);
                }
                return at;
            }
            foreach (var kv in places)
            {
                var list = kv.Value;
                if (list.Count <= MaxPlacesUnseen || list.Count(p => p.Node == null) <= MaxPlacesUnseen)
                    continue;
                var unseen = list.Where(p => p.Node == null).OrderByDescending(p => Ran(p.Caller)).ToList();
                foreach (var (caller, _, callee) in unseen.Skip(MaxPlacesUnseen))
                {
                    if (!_mutedPlaces.TryGetValue((caller.Id, callee), out var place))
                        continue;
                    if (place.Share == 0)
                        _mutedPlaces.Remove((caller.Id, callee));
                    else if (leftOut.TryGetValue(kv.Key, out var others))
                        others.Add(place);
                    else
                        leftOut[kv.Key] = new List<MutedPlace> { place };
                }
                list.RemoveAll(p => p.Node == null);
                list.AddRange(unseen.Take(MaxPlacesUnseen));
            }
            return leftOut;
        }

        void ShareMuted(TreeNode root, Dictionary<(ulong, ulong), List<(TreeNode Caller, TreeNode? Node, ulong Callee)>> places,
            Dictionary<(ulong, ulong), List<MutedPlace>> leftOut, FunctionTotals totals, ulong now)
        {
            string scope = MutedScope(root, totals);
            Dictionary<ulong, ulong>? lastEntries = null; // per muted function: its last recorded call in the tree
            foreach (var kv in places)
            {
                ulong count = MutedPair(kv.Value[0].Caller, kv.Key.Item2, totals).Count;
                // None, nor any handed out before (a thread that made them all has another name now: its calls went with it, but
                // the rest of the shares stayed for good, 250 calls of 500 shown twice).
                if (count == 0 && (!_mutedPairShared.TryGetValue((scope, kv.Key.Item1, kv.Key.Item2), out long before) || before == 0))
                    continue;
                // Per place: its calls recorded that the pair tables counted. All when its last came before they were read;
                // else as last seen (a new place: none). The tables are read every few updates, the events with every one:
                // calls recorded after the tables' read were taken from the other places' shares as if counted, and not
                // given back when the tables counted them (A's 100 shown as 80 for good, B's 20 recorded after the read).
                var counted = new long[kv.Value.Count];
                for (int i = 0; i < counted.Length; i++)
                {
                    var (caller, n, callee) = kv.Value[i];
                    long recorded = Recorded(n);
                    counted[i] = n == null || n.LastEntryTsc <= PairTsc ? recorded
                        : _mutedPlaces.TryGetValue((caller.Id, callee), out var was) ? Math.Min(was.Counted, recorded) : 0;
                }
                long unrecorded = Math.Max(0, (long)count - counted.Sum());
                var pairKey = (scope, kv.Key.Item1, kv.Key.Item2);
                if (!_mutedPairShared.TryGetValue(pairKey, out long shared))
                {
                    lastEntries ??= LastEntries(root, places.Keys.Select(k => k.Item2));
                    _mutedPairShared[pairKey] = FirstShare(kv.Value, counted, unrecorded, lastEntries.TryGetValue(kv.Key.Item2, out ulong last) ? last : 0);
                    continue;
                }
                long grew = unrecorded - shared;
                // Who ran since the pair's calls were last handed out (not since the last update: the pair's count comes
                // from the flow analysis, every few updates; a thread's last calls came in it after its events, when no
                // place had run since the update before, and were dropped: endcounts x1,900,000 of 2,000,000), and how
                // often; and whose calls counted grew since the last update (by how many).
                var ran = new List<(MutedPlace Place, long Weight)>();
                var countedGrew = new List<(MutedPlace Place, long By)>();
                for (int i = 0; i < counted.Length; i++)
                {
                    var (caller, _, callee) = kv.Value[i];
                    var anchor = MutedAnchor(caller);
                    ulong anchorTsc = anchor?.LastTsc ?? 0;
                    long anchorCount = anchor?.Count ?? 0;
                    // A new place: its calls counted are its own, and it ran (once) until the next calls are handed out. It
                    // ran only in the update it came: calls the tables counted later were kept for none.
                    if (!_mutedPlaces.TryGetValue((caller.Id, callee), out var seen))
                        _mutedPlaces[(caller.Id, callee)] = seen = new MutedPlace { AnchorCount = anchorCount, Counted = counted[i] };
                    if (anchor == null || anchor.Count > anchor.Completed || anchorTsc != seen.AnchorTsc)
                        ran.Add((seen, Math.Max(1, anchorCount - seen.AnchorCount)));
                    if (counted[i] > seen.Counted)
                        countedGrew.Add((seen, counted[i] - seen.Counted));
                    seen.Counted = counted[i];
                }
                if (grew < 0)
                {
                    // Fewer not recorded than handed out: calls the tables counted were read as recorded calls since (the
                    // tables are read after the events). Taken back where they were recorded, then from the largest shares;
                    // what none has is taken from the next calls (the sum of the shares stays what was handed out).
                    // Also from places left out this time (LimitPlaces): their shares stayed, 1,000 calls were shown as 1,250.
                    long back = -grew;
                    foreach (var (place, by) in countedGrew.Concat(kv.Value.Select(p => _mutedPlaces[(p.Caller.Id, p.Callee)])
                        .Concat(leftOut.TryGetValue(kv.Key, out var others) ? others : Enumerable.Empty<MutedPlace>())
                        .OrderByDescending(p => p.Share).Select(p => (Place: p, By: long.MaxValue))))
                    {
                        if (back == 0)
                            break;
                        long take = Math.Min(back, Math.Min(by, place.Share));
                        place.Share -= take;
                        back -= take;
                    }
                    _mutedPairShared[pairKey] = unrecorded + back;
                    continue;
                }
                // None ran since: kept for the next places that do (the pair's count can come before their events).
                if (grew == 0 || ran.Count == 0)
                    continue;
                _mutedPairShared[pairKey] = unrecorded;
                var parts = Split(grew, ran.Select(r => (double)r.Weight).ToList());
                for (int i = 0; i < ran.Count; i++)
                {
                    var place = ran[i].Place;
                    place.Share += parts[i];
                    if (parts[i] > 0)
                    {
                        place.Calls10 = MutedCalls10(place, now) + parts[i];
                        place.GrewAt = now;
                    }
                }
                // Their activity from here on is what the next calls are handed out by.
                foreach (var (caller, _, callee) in kv.Value)
                {
                    var anchor = MutedAnchor(caller);
                    var place = _mutedPlaces[(caller.Id, callee)];
                    place.AnchorTsc = anchor?.LastTsc ?? 0;
                    place.AnchorCount = anchor?.Count ?? 0;
                }
            }
        }

        // A muted call's calls recorded at its place (before it was muted): its node's.
        static long Recorded(TreeNode? n) => n?.Count ?? 0;

        // How much a place was called, to split by: its calls recorded, or (none: muted before) the most of one of its calls.
        static long Activity(TreeNode? n) => n == null ? 0 : Math.Max(n.Count, n.Children.Count > 0 ? n.Children.Max(c => c.Count) : 0);

        // Per function asked: its last recorded call in the tree (an entry: a call that returned after it was muted was
        // entered before, its return said nothing about when the muting came). One walk per
        // tree, not one per pair (8,000 pairs seen the first time: 1.3 s).
        static Dictionary<ulong, ulong> LastEntries(TreeNode root, IEnumerable<ulong> functions)
        {
            var asked = new HashSet<ulong>(functions);
            var last = new Dictionary<ulong, ulong>();
            var stack = new Stack<TreeNode>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n.LastEntryTsc != 0 && asked.Contains(n.Function) && (!last.TryGetValue(n.Function, out ulong at) || n.LastEntryTsc > at))
                    last[n.Function] = n.LastEntryTsc;
                foreach (var c in n.Children)
                    stack.Push(c);
            }
            return last;
        }

        // A pair seen the first time: its calls not recorded shared out once. A place whose recorded call ended before the
        // function's last recorded call (anywhere in the tree) was made while the function was still recorded: its calls
        // recorded are all of them, exactly (no share). The share by the calls recorded gave a place that made one call at
        // the thread's start "x31" (few calls recorded before it was muted, one of them there; a large program). The
        // others share the calls not recorded by how much they were called (none recorded: by their callers' calls).
        // Returns the calls handed out: none when no place takes them (they wait for a place that runs; they were taken
        // as handed out, lost to all later places).
        long FirstShare(List<(TreeNode Caller, TreeNode? Node, ulong Callee)> places, long[] counted, long unrecorded, ulong lastEntry)
        {
            ulong callee = places[0].Callee;
            var rest = new List<((int, ulong) Place, TreeNode Caller, long Weight, long Counted)>();
            for (int i = 0; i < places.Count; i++)
            {
                var (caller, n, _) = places[i];
                var place = (caller.Id, callee);
                var anchor = MutedAnchor(caller);
                if (anchor != null && anchor.Count == anchor.Completed && anchor.LastTsc != 0 && anchor.LastTsc <= lastEntry)
                    _mutedPlaces[place] = new MutedPlace { AnchorTsc = anchor.LastTsc, AnchorCount = anchor.Count, Counted = counted[i] };
                else
                    rest.Add((place, caller, Activity(n), counted[i]));
            }
            if (rest.Count == 0)
                return 0;
            bool byActivity = rest.Any(r => r.Weight > 0);
            var parts = Split(unrecorded, rest.Select(r => (double)(byActivity ? r.Weight : Math.Max(1, r.Caller.Count))).ToList());
            for (int i = 0; i < rest.Count; i++)
            {
                var anchor = MutedAnchor(rest[i].Caller);
                _mutedPlaces[rest[i].Place] = new MutedPlace { Share = parts[i], AnchorTsc = anchor?.LastTsc ?? 0, AnchorCount = anchor?.Count ?? 0, Counted = rest[i].Counted };
            }
            return unrecorded;
        }

        // Its calls at the place: those recorded there (its node's) and its share of those not recorded.
        long? MutedCountAt(TreeNode caller, ulong callee, TreeNode? node) =>
            _mutedPlaces.TryGetValue((caller.Id, callee), out var seen) ? Recorded(node) + seen.Share : (long?)null;

        ulong MutedGrewAt(TreeNode n) => n.Parent != null && _mutedPlaces.TryGetValue((n.Parent.Id, n.Function), out var seen) ? seen.GrewAt : 0;

        double MutedCalls10(MutedPlace place, ulong now) =>
            place.GrewAt == 0 || now <= place.GrewAt ? place.Calls10 : place.Calls10 * Math.Exp(-(double)(now - place.GrewAt) / (_tscPerSecond * RecentWindow));

        // The calls a second of a muted call at its place that are only counted (not recorded).
        double MutedPerSecond(TreeNode n, ulong now) =>
            n.Parent != null && _mutedPlaces.TryGetValue((n.Parent.Id, n.Function), out var seen) ? MutedCalls10(seen, now) / RecentWindow : 0;

        // A muted function its caller has no recorded call of: since its count last grew, and its calls a second.
        (double AgoMs, double PerSecond) MutedCalleeTimes(TreeNode caller, ulong callee, ulong now) =>
            _mutedPlaces.TryGetValue((caller.Id, callee), out var seen) ? (MutedAgo(seen.GrewAt, double.NaN, now), MutedCalls10(seen, now) / RecentWindow) : (double.NaN, 0);

        // The later of its last event and its count's last growth.
        double MutedAgo(ulong grewAt, double eventAgoMs, ulong now)
        {
            if (grewAt == 0 || now < grewAt)
                return eventAgoMs;
            double grewAgo = Ms(now - grewAt);
            return double.IsNaN(eventAgoMs) ? grewAgo : Math.Min(eventAgoMs, grewAgo);
        }

        // The time values of a node, as Snapshot gives them (one formula for both).
        (double LastAgoMs, double BusyShare, double TimeShare) TimeValues(TreeNode n, ulong now, int threads) =>
            (n.LastTsc != 0 && now >= n.LastTsc ? Ms(now - n.LastTsc) : double.NaN,
             Math.Min(1, Faded(n.Busy, n.BusyAt, now) / (_tscPerSecond * BusyWindow) / threads),
             Math.Min(1, Faded(n.Time, n.BusyAt, now) / (_tscPerSecond * BusyWindow) / threads));

        // ---- What Snapshot and Unrecorded read from outside the tree: through these, noted while a kind is built.

        bool MutedInput(ulong function)
        {
            bool muted = IsMuted?.Invoke(function) == true;
            if (_inputs != null)
                _inputs.Muted[function] = muted;
            return muted;
        }

        bool PairHasInput(ulong function)
        {
            bool has = _pairCallees.ContainsKey(function);
            if (_inputs != null)
                _inputs.PairHas[function] = has;
            return has;
        }

        bool PairCalleesEmptyInput()
        {
            bool empty = _pairCallees.Count == 0;
            if (_inputs != null)
                _inputs.PairCalleesEmpty = empty;
            return empty;
        }

        List<(ulong Callee, long Count)>? PairCalleesInput(ulong caller)
        {
            var known = _pairCallees.TryGetValue(caller, out var k) ? k : null;
            if (_inputs != null)
                _inputs.PairCallees[caller] = known;
            return known;
        }

        // What a function calls, in the order it made each the first time: the runtime's table has a thread's pairs in that order,
        // also of functions never recorded. Kept (a thread ends, its pairs go), new ones at the end; only for the callers asked for.
        readonly Dictionary<ulong, Dictionary<ulong, int>> _calleeOrder = new Dictionary<ulong, Dictionary<ulong, int>>();
        Dictionary<ulong, int> CalleeOrder(ulong caller)
        {
            if (!_calleeOrder.TryGetValue(caller, out var order))
                _calleeOrder[caller] = order = new Dictionary<ulong, int>();
            if (_pairCallees.TryGetValue(caller, out var now))
                foreach (var (callee, _) in now)
                    if (!order.ContainsKey(callee))
                        order[callee] = order.Count;
            return order;
        }

        Dictionary<ulong, int> CalleeOrderInput(ulong caller)
        {
            var order = CalleeOrder(caller);
            if (_inputs != null)
                _inputs.CalleeOrder[caller] = order.Count;
            return order;
        }

        List<ulong>? MutedCalleesInput(ulong caller)
        {
            var muted = _mutedCallees.TryGetValue(caller, out var m) ? m : null;
            if (_inputs != null)
                _inputs.MutedCallees[caller] = muted;
            return muted;
        }

        (ulong Count, ulong Ticks) PairInput(string kind, ulong caller, ulong callee)
        {
            var pair = PairOf!(kind, caller, callee);
            if (_inputs != null)
                _inputs.Pairs[(caller, callee)] = pair;
            return pair;
        }

        // The kind's name now (a thread can get another one), of a thread that has its slot no more: the name it had.
        string KindInput(OtherThread thread)
        {
            var kind = ThreadKind(thread.Slot, thread.Generation);
            if (_inputs != null)
                _inputs.ThreadKinds[(thread.Slot, thread.Generation)] = kind;
            return kind ?? thread.Kind;
        }
        string? ThreadKind(int slot, uint generation) =>
            !_currentGeneration.TryGetValue(slot, out uint now) || now == generation ? SlotKind(slot) : null;

        string? EndpointInput(ulong handle)
        {
            var endpoint = EndpointOf(handle);
            if (_inputs != null)
                _inputs.Endpoints[handle] = endpoint;
            return endpoint;
        }

        // ---- Reuse

        // Why the kind's last tree cannot be used now (null: it can).
        // newCounts: the pair table's calls grown since, per caller and callee: for its rows not recorded (Refreshed).
        string? Changed(KindTree t, string kind, TreeNode root, TreeNode entry, out Dictionary<ulong, Dictionary<ulong, long>>? newCounts)
        {
            newCounts = null;
            if (t.TreeRoot != root || t.Entry != entry)
                return "entry";
            if (t.Revision != RevisionOf(kind))
                return "events";
            // Built in a replay's slice of an update (its muted calls not shared out, with the pair counts of the update's
            // end): at the whole update nothing else changed, and the share was never made.
            if (SharesMutedCalls && !t.SharedMuted)
                return "muted share";
            if (t.Functions != FunctionInfo.Revision)
                return "names";
            if (t.RecordDepth != RecordDepth || t.MinRecordDepth != MinRecordDepth || t.DepthChanges != _depthHistory.Count)
                return "depth";
            // The budget's checks give the same answers if it is where it was, or far enough from its end both times.
            if (t.BudgetIn != _unrecordedRows && (t.BudgetIn + t.BudgetUsed >= MaxUnrecordedRows || _unrecordedRows + t.BudgetUsed >= MaxUnrecordedRows))
                return "budget";
            var i = t.Inputs;
            if (i.PairCalleesEmpty is bool empty && empty != (_pairCallees.Count == 0))
                return "pair table";
            foreach (var kv in i.Muted)
                if ((IsMuted?.Invoke(kv.Key) == true) != kv.Value)
                    return "muted";
            foreach (var kv in i.PairHas)
                if (_pairCallees.ContainsKey(kv.Key) != kv.Value)
                    return "pair table";
            foreach (var kv in i.PairCallees)
            {
                var now = _pairCallees.TryGetValue(kv.Key, out var k) ? k : null;
                if (SameList(now, kv.Value))
                    continue;
                if (NewCounts(kv.Value, now) is not { } counts)
                    return "pair callees";
                (newCounts ??= new Dictionary<ulong, Dictionary<ulong, long>>())[kv.Key] = counts;
            }
            if (newCounts != null)
            {
                // Which rows there are goes by the counts only where the budget ends (the most called first: MariaDB's main reaches
                // it): the same as long as none has overtaken another ...
                if (t.BudgetIn + t.BudgetUsed >= MaxUnrecordedRows)
                    foreach (ulong caller in newCounts.Keys)
                        if (!MostCalledFirst(i.PairCallees[caller]!).Select(c => c.Callee).SequenceEqual(MostCalledFirst(_pairCallees[caller]).Select(c => c.Callee)))
                            return "pair callees, budget";
                // ... and for the calls all recorded at other places: now there are some that are not.
                foreach (var kv in i.AllRecorded)
                    if (newCounts.TryGetValue(kv.Key.Caller, out var counts) && counts.TryGetValue(kv.Key.Callee, out long count) && count > kv.Value)
                        return "pair callees, all recorded";
            }
            foreach (var kv in i.CalleeOrder)
                if (CalleeOrder(kv.Key).Count != kv.Value)
                    return "callee order";
            foreach (var kv in i.MutedCallees)
                if (!SameList(_mutedCallees.TryGetValue(kv.Key, out var now) ? now : null, kv.Value))
                    return "muted callees";
            foreach (var kv in i.Pairs)
                if (PairOf == null || PairOf(kind, kv.Key.Caller, kv.Key.Callee) != kv.Value)
                    return "pair counts";
            foreach (var kv in i.ThreadKinds)
                if (ThreadKind(kv.Key.Slot, kv.Key.Generation) != kv.Value)
                    return "thread kinds";
            foreach (var kv in i.Endpoints)
                if (EndpointOf(kv.Key) != kv.Value)
                    return "endpoints";
            return null;
        }

        // The order the budget goes by.
        static IEnumerable<(ulong Callee, long Count)> MostCalledFirst(List<(ulong Callee, long Count)> callees) => callees.OrderByDescending(c => c.Count);

        // The same callees in the same order, their calls only grown: those now. Null: anything else.
        static Dictionary<ulong, long>? NewCounts(List<(ulong Callee, long Count)>? was, List<(ulong Callee, long Count)>? now)
        {
            if (was == null || now == null || was.Count != now.Count)
                return null;
            var counts = new Dictionary<ulong, long>(now.Count);
            for (int i = 0; i < now.Count; i++)
            {
                if (now[i].Callee != was[i].Callee || now[i].Count < was[i].Count || counts.ContainsKey(now[i].Callee))
                    return null;
                counts[now[i].Callee] = now[i].Count;
            }
            return counts;
        }

        static bool SameList<T>(List<T>? a, List<T>? b)
        {
            if (a == null || b == null)
                return a == b;
            if (a.Count != b.Count)
                return false;
            var eq = EqualityComparer<T>.Default;
            for (int i = 0; i < a.Count; i++)
                if (!eq.Equals(a[i], b[i]))
                    return false;
            return true;
        }

        // The kind's tree for the page: its last one again if nothing it shows changed, else built (and kept).
        CallTreeNode KindTreeOf(TreeNode root, TreeNode entry, string kind, Func<ulong, FunctionInfo> function, ulong now, int threads)
        {
            int budgetIn = _unrecordedRows;
            if (_kindTrees.TryGetValue(kind, out var last))
            {
                string? why = Changed(last, kind, root, entry, out var newCounts);
                if (why == null)
                {
                    CallTreeNode reused;
                    using (Perf.Time("trees: reuse"))
                        reused = Refreshed(last.Root, last.Sources, now, threads, newCounts);
                    _unrecordedRows += last.BudgetUsed;
                    TreesReused++;
                    Perf.Count("trees: reused", 1);
                    if (VerifyReuse)
                        Verify(reused, root, entry, kind, function, now, threads, budgetIn, last.BudgetUsed);
                    return reused;
                }
                Perf.Count("trees: built again: " + why, 1);
                Perf.Count("trees: built again: " + kind + ": " + why, 1);
            }
            else
                Perf.Count("trees: built: first", 1);
            // The revisions before the build: a name resolved while building counts as a change for the next time.
            var t = new KindTree
            {
                TreeRoot = root, Entry = entry, Revision = RevisionOf(kind), Functions = FunctionInfo.Revision,
                RecordDepth = RecordDepth, MinRecordDepth = MinRecordDepth, DepthChanges = _depthHistory.Count, BudgetIn = budgetIn,
                SharedMuted = SharesMutedCalls,
            };
            _inputs = t.Inputs;
            _sources = t.Sources;
            try
            {
                t.Root = TreeOf(root, entry, kind, function, now, threads, false);
            }
            finally
            {
                _inputs = null;
                _sources = null;
            }
            t.BudgetUsed = _unrecordedRows - budgetIn;
            _kindTrees[kind] = t;
            return t.Root;
        }

        // A copy of a tree as built, with the time values of now, and the calls of now of its rows from the pair table.
        CallTreeNode Refreshed(CallTreeNode built, Dictionary<CallTreeNode, TreeNode> sources, ulong now, int threads,
            Dictionary<ulong, Dictionary<ulong, long>>? newCounts)
        {
            var copy = built.Copy();
            if (sources.TryGetValue(built, out var n))
            {
                (copy.LastAgoMs, copy.BusyShare, copy.TimeShare) = TimeValues(n, now, threads);
                (copy.RecentSelfBusy, copy.RecentCallsPerSecond, copy.RecentTime) = RecentValues(n, now);
                copy.CallsPerSecond = copy.RecentCallsPerSecond + MutedPerSecond(n, now);
                // As Snapshot: since its count last grew (reused: the pair counts are the same). Not with no calls in the pair (no
                // average): they are another kind's now, the thread that made them has another name.
                if (copy.MutedFrame && !double.IsNaN(copy.AverageMs))
                    copy.LastAgoMs = MutedAgo(MutedGrewAt(n), copy.LastAgoMs, now);
            }
            if (built.Calls.Count > 0)
            {
                var calls = new List<CallTreeNode>(built.Calls.Count);
                var counts = newCounts != null && newCounts.TryGetValue(built.FunctionId, out var grown) ? grown : null;
                foreach (var c in built.Calls)
                {
                    var call = Refreshed(c, sources, now, threads, newCounts);
                    if (counts != null && c.Unrecorded && counts.TryGetValue(c.FunctionId, out long count))
                        call.Count = count;
                    if (n != null && c.Muted && c.Id == 0) // of a muted function with no recorded call there: its caller's place
                        (call.LastAgoMs, call.CallsPerSecond) = MutedCalleeTimes(n, c.FunctionId, now);
                    calls.Add(call);
                }
                copy.Calls = calls;
            }
            return copy;
        }

        // THREADINSIGHT_VERIFY_REUSE: the reused tree against one built now (from the same budget).
        void Verify(CallTreeNode reused, TreeNode root, TreeNode entry, string kind, Func<ulong, FunctionInfo> function, ulong now, int threads,
            int budgetIn, int budgetUsed)
        {
            int after = _unrecordedRows;
            _unrecordedRows = budgetIn;
            var fresh = TreeOf(root, entry, kind, function, now, threads, false);
            int used = _unrecordedRows - budgetIn;
            _unrecordedRows = after;
            var differences = new List<string>();
            if (used != budgetUsed)
                differences.Add($"budget used {budgetUsed} reused, {used} built");
            Compare(reused, fresh, differences);
            Perf.Count("trees: verified", 1);
            if (differences.Count == 0)
                return;
            Perf.Count("trees: verify differences", differences.Count);
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "threadinsight-reuse.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} {kind}: {differences.Count} differences" + Environment.NewLine +
                    string.Join(Environment.NewLine, differences.Take(20).Select(d => "  " + d)) + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }

        static readonly System.Reflection.PropertyInfo[] NodeProperties = typeof(CallTreeNode).GetProperties()
            .Where(p => p.Name != nameof(CallTreeNode.Calls)).ToArray();

        static void Compare(CallTreeNode a, CallTreeNode b, List<string> differences)
        {
            if (differences.Count > 100)
                return;
            foreach (var p in NodeProperties)
            {
                object? x = p.GetValue(a), y = p.GetValue(b);
                bool same = x is double dx && y is double dy ? dx.Equals(dy) // NaN equals NaN
                    : x is System.Collections.IEnumerable ex && y is System.Collections.IEnumerable ey && !(x is string)
                        ? ex.Cast<object?>().SequenceEqual(ey.Cast<object?>())
                        : Equals(x, y);
                if (!same)
                    differences.Add($"{a.Key}: {p.Name} {Text(x)} reused, {Text(y)} built");
            }
            if (a.Calls.Count != b.Calls.Count)
            {
                differences.Add($"{a.Key}: {a.Calls.Count} calls reused, {b.Calls.Count} built");
                return;
            }
            for (int i = 0; i < a.Calls.Count; i++)
                Compare(a.Calls[i], b.Calls[i], differences);
        }

        static string Text(object? value) =>
            value is System.Collections.IEnumerable e && !(value is string) ? "[" + string.Join(",", e.Cast<object?>()) + "]" : value?.ToString() ?? "null";
    }
}
