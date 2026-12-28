// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    // A thread kind that gets another name while its threads run. Two cases:
    // - The function it is named after is shown by another name: a second function of its name came, both are told apart
    //   ("ThreadProc" of two files). The kind's tree stays, under the new name (RenameKind).
    // - The thread is named after another function (FlowAnalysis.Settle: a line logged at its start, then its loop), or its
    //   function's name was not known yet. Its calls are in the other kind's tree, placed for that name's entry: taken out of
    //   it, and made again in the new kind's from the thread's events, kept for that since its start (History).
    // Before, the thread's tree started again in both cases, and the old name stayed as a thread kind without threads.
    internal sealed partial class StoryBuilder
    {
        // A thread's events since the first one read of it: as long as they are few (a thread is renamed soon after its start).
        sealed class History
        {
            public uint Generation;
            public List<RawEvent> Events = new List<RawEvent>();
            public List<int> Gaps = new List<int>(); // lost events before the event of this number
            public bool Full;                        // more than are kept: a rename starts its tree again
        }
        readonly Dictionary<int, History> _history = new Dictionary<int, History>();
        int _historyCount;
        const int MaxHistory = 20_000, MaxAllHistory = 500_000; // events, per thread and of all threads (32 bytes each)

        History HistoryOf(int slot, uint generation)
        {
            if (!_history.TryGetValue(slot, out var h) || h.Generation != generation)
            {
                ForgetHistory(slot);
                _history[slot] = h = new History { Generation = generation };
            }
            return h;
        }

        void Remember(History h, in RawEvent e)
        {
            if (h.Full)
                return;
            if (h.Events.Count >= MaxHistory)
            {
                Drop(h);
                return;
            }
            h.Events.Add(e);
            if (++_historyCount <= MaxAllHistory)
                return;
            // Of the threads without a call for longest: most ended, or have had their name for long. (The new ones' were not
            // kept: 25 threads that had ended took all the room, until another thread came into their slots.)
            foreach (var old in _history.Values.Where(x => x != h && x.Events.Count > 0).OrderBy(x => x.Events[x.Events.Count - 1].Tsc).ToList())
            {
                Drop(old);
                if (_historyCount <= MaxAllHistory * 3 / 4)
                    break;
            }
        }

        void Drop(History h)
        {
            h.Full = true;
            _historyCount -= h.Events.Count;
            h.Events = new List<RawEvent>();
            h.Gaps = new List<int>();
        }

        void ForgetHistory(int slot)
        {
            if (!_history.TryGetValue(slot, out var h))
                return;
            _historyCount -= h.Events.Count;
            _history.Remove(slot);
        }

        void HistoryGap(int slot)
        {
            if (_history.TryGetValue(slot, out var h) && !h.Full)
                h.Gaps.Add(h.Events.Count);
        }

        // Per kind: how many threads' events are in its tree, ended ones too; per slot: its thread's kind there.
        readonly Dictionary<string, int> _contributors = new Dictionary<string, int>(StringComparer.Ordinal);
        readonly Dictionary<int, (uint Generation, string Kind)> _contributes = new Dictionary<int, (uint, string)>();
        internal int ContributorKinds => _contributors.Count;
        internal int ContributorsOf(string kind) => _contributors.TryGetValue(kind, out int n) ? n : 0;

        internal void NoteContributor(string kind, int slot, uint generation)
        {
            if (_contributes.TryGetValue(slot, out var had) && had.Generation == generation && had.Kind == kind)
                return;
            _contributes[slot] = (generation, kind);
            _contributors[kind] = ContributorsOf(kind) + 1;
        }

        readonly List<(string Old, string Now)> _kindsGone = new List<(string, string)>();
        /// <summary>The kinds that are gone since the last call, all their threads named otherwise now: by which name (the view's
        /// boxes and its thread list follow).</summary>
        public List<(string Old, string Now)> TakeKindsGone()
        {
            var gone = _kindsGone.ToList();
            _kindsGone.Clear();
            return gone;
        }

        /// <summary>Functions shown by another name since the last update.</summary>
        public List<(string Old, string Now)> FunctionsRenamed { get; } = new List<(string, string)>();

        // Kinds whose function is shown by another name now.
        long _namesFollowed = -1;
        void FollowNames(Func<ulong, FunctionInfo> function)
        {
            // Kinds whose entry was never seen (their threads were in it when the viewer attached): by the name.
            foreach (var (old, now) in FunctionsRenamed)
                if (_treeRoots.TryGetValue(old, out var tree) && tree.EntryFunction == 0 && !_treeRoots.ContainsKey(now))
                    RenameKind(old, now);
            FunctionsRenamed.Clear();
            if (_namesFollowed == FunctionInfo.Revision)
                return;
            _namesFollowed = FunctionInfo.Revision;
            foreach (var (kind, root) in _treeRoots.Select(kv => (kv.Key, kv.Value)).ToList())
                if (root.EntryFunction != 0 && function(root.EntryFunction).Display is string now && now != kind && !_treeRoots.ContainsKey(now))
                    RenameKind(kind, now);
        }

        void RenameKind(string old, string now)
        {
            static void Move<T>(Dictionary<string, T> d, string old, string now)
            {
                if (d.TryGetValue(old, out var v))
                {
                    d.Remove(old);
                    d[now] = v;
                }
            }
            void Name(TreeNode root)
            {
                var stack = new Stack<TreeNode>();
                stack.Push(root);
                while (stack.Count > 0)
                {
                    var n = stack.Pop();
                    n.Kind = now;
                    foreach (var c in n.Children)
                        stack.Push(c);
                }
            }
            Name(_treeRoots[old]);
            foreach (var root in _slotRoots.Values.Where(r => r.Kind == old).ToList())
                Name(root);
            Move(_treeRoots, old, now);
            Move(_treeSizes, old, now);
            Move(_treeDropped, old, now);
            Move(_contributors, old, now);
            Move(_lostByKind, old, now);
            foreach (var key in _byCall.Keys.Where(k => k.Kind == old).ToList())
            {
                _byCall[(now, key.Function, key.Depth)] = _byCall[key];
                _byCall.Remove(key);
            }
            foreach (var key in _mutedPairShared.Keys.Where(k => k.Scope == old).ToList())
            {
                _mutedPairShared[(now, key.Caller, key.Callee)] = _mutedPairShared[key];
                _mutedPairShared.Remove(key);
            }
            foreach (var key in _waitAnswers.Keys.Where(k => k.Kind == old).ToList())
            {
                _waitAnswers[(now, key.Wait)] = _waitAnswers[key];
                _waitAnswers.Remove(key);
            }
            foreach (int slot in _kindOfSlot.Where(kv => kv.Value == old).Select(kv => kv.Key).ToList())
                _kindOfSlot[slot] = now;
            foreach (var key in _kindOfGeneration.Where(kv => kv.Value == old).Select(kv => kv.Key).ToList())
                _kindOfGeneration[key] = now; // events of an older thread, read later
            foreach (int slot in _contributes.Where(kv => kv.Value.Kind == old).Select(kv => kv.Key).ToList())
                _contributes[slot] = (_contributes[slot].Generation, now);
            _kindTrees.Remove(old);
            Touch(now);
        }

        // newThreads: slots another thread took (a marker in their events): not renamed, their old thread's state goes at the
        // marker.
        void RenamedKinds(Dictionary<int, string> slotKinds, HashSet<int> newThreads, IReadOnlyDictionary<int, uint> generations, Func<ulong, FunctionInfo> function)
        {
            FollowNames(function);
            var renamed = new List<(int Slot, string Old, string Now, bool Contributed)>();
            foreach (var kv in slotKinds)
            {
                if (!newThreads.Contains(kv.Key) && _kindOfSlot.TryGetValue(kv.Key, out var before) && before != kv.Value)
                {
                    uint generation = generations.TryGetValue(kv.Key, out uint g) ? g : 0;
                    renamed.Add((kv.Key, before, kv.Value, _contributes.TryGetValue(kv.Key, out var its) && its.Kind == before && its.Generation == generation));
                }
                _kindOfSlot[kv.Key] = kv.Value;
            }
            if (renamed.Count == 0)
                return;
            var running = new HashSet<string>(slotKinds.Values, StringComparer.Ordinal);
            var again = new List<(int Slot, string Now)>();
            foreach (var kind in renamed.GroupBy(r => r.Old))
            {
                // The old name goes with them only if no other thread had it (a kind with other, ended threads' calls lost
                // them all: a swapped plugin's thread named after the old build at first, renamed then, took the old
                // build's threads' tree along). By thread, not slot.
                bool gone = !running.Contains(kind.Key) && ContributorsOf(kind.Key) == kind.Count(r => r.Contributed);
                // More events than are kept: the tree stays as it is, under the new name (the calls so far next to the new
                // function's); if there is one of that name already, the old one stays, its threads ended.
                if (gone && kind.Any(r => r.Contributed && !Whole(r.Slot)))
                {
                    string now = kind.First().Now;
                    if (_treeRoots.TryGetValue(kind.Key, out var tree) && !_treeRoots.ContainsKey(now) && kind.All(r => r.Now == now))
                    {
                        tree.EntryFunction = 0; // another one from its next call on
                        RenameKind(kind.Key, now);
                        _kindsGone.Add((kind.Key, now));
                        continue;
                    }
                    gone = false;
                }
                if (!gone && kind.Where(r => r.Contributed && Whole(r.Slot)).Select(r => r.Slot).ToList() is { Count: > 0 } leaving)
                {
                    TakeOut(kind.Key, leaving);
                    _contributors[kind.Key] -= leaving.Count;
                }
                foreach (var r in kind)
                {
                    bool whole = r.Contributed && Whole(r.Slot);
                    if (whole)
                        _contributes.Remove(r.Slot);
                    if (whole)
                        again.Add((r.Slot, r.Now));
                    else
                    {
                        ForgetTreeStack(r.Slot);
                        _slots.Remove(r.Slot);
                    }
                }
                if (!gone)
                    continue;
                ForgetKind(kind.Key);
                _contributors.Remove(kind.Key);
                _kindsGone.Add((kind.Key, kind.First().Now));
            }
            // After all that goes (what is found by kind is kept within an update, StoryMemo).
            foreach (var (slot, now) in again)
                MakeAgain(slot, now, function);
        }

        bool Whole(int slot) => _history.TryGetValue(slot, out var h) && !h.Full;

        // The calls of threads out of their kind's tree, where other threads stay (the threads' own trees have them).
        void TakeOut(string kind, List<int> slots)
        {
            Touch(kind);
            // The threads that stay, by the merged tree's nodes: whose the last call and the last durations are now.
            var staying = new Dictionary<int, List<TreeNode>>();
            foreach (var root in _slotRoots.Where(kv => kv.Value.Kind == kind && !slots.Contains(kv.Key)).Select(kv => kv.Value))
                foreach (var n in Below(root))
                    if (staying.TryGetValue(n.MergedId, out var there))
                        there.Add(n);
                    else
                        staying[n.MergedId] = new List<TreeNode> { n };
            var muted = _mutedPlaces.Keys.ToLookup(k => k.Caller, k => k.Callee);
            var taken = new HashSet<TreeNode>();
            foreach (int slot in slots)
            {
                if (!_slotRoots.TryGetValue(slot, out var root) || root.Kind != kind)
                    continue;
                var nodes = new List<(TreeNode Own, TreeNode All)>();
                foreach (var own in Below(root))
                    if (_treeNodes.TryGetValue(own.MergedId, out var all))
                        nodes.Add((own, all));
                // The calls only counted that were made in its calls, by its part of them (before those are taken out). Left
                // there, they were taken from the largest places later: a thread that stayed lost 396 of its 600 calls.
                foreach (var (own, all) in nodes)
                    foreach (ulong callee in muted[all.Id])
                        if (MutedAnchor(all) is TreeNode anchor && MutedAnchor(own) is TreeNode ownAnchor && _mutedPlaces.TryGetValue((all.Id, callee), out var place))
                        {
                            GiveBack(kind, all, callee, place, anchor.Count > 0 ? (long)Math.Round(place.Share * Math.Min(1, ownAnchor.Count / (double)anchor.Count)) : 0);
                            place.AnchorCount = Math.Max(0, place.AnchorCount - ownAnchor.Count);
                        }
                foreach (var (own, all) in nodes)
                {
                    all.TakeOut(own);
                    taken.Add(all);
                }
            }
            foreach (var all in taken)
            {
                if (all.Count > 0 && staying.TryGetValue(all.Id, out var others))
                {
                    all.LastTsc = others.Max(o => o.LastTsc);
                    all.LastEntryTsc = others.Max(o => o.LastEntryTsc);
                    all.KeepWaitsOf(others);
                }
                if (IsGone(all) || all.Count == 0 && all.Children.All(IsGone))
                    foreach (ulong callee in muted[all.Id])
                        if (_mutedPlaces.TryGetValue((all.Id, callee), out var place))
                        {
                            GiveBack(kind, all, callee, place, place.Share);
                            _mutedPlaces.Remove((all.Id, callee));
                        }
            }
        }

        void GiveBack(string kind, TreeNode caller, ulong callee, MutedPlace place, long calls)
        {
            place.Share -= calls;
            var pair = (kind, caller.Function, callee);
            if (calls != 0 && _mutedPairShared.TryGetValue(pair, out long shared))
                _mutedPairShared[pair] = shared - calls;
        }

        // Its calls on all levels (without itself).
        static IEnumerable<TreeNode> Below(TreeNode root)
        {
            var stack = new Stack<TreeNode>(root.Children);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                yield return n;
                foreach (var c in n.Children)
                    stack.Push(c);
            }
        }

        // A renamed thread's tree from its events so far. What they did to others is done (the waits they ended, the links to
        // their wakers, who has a mutex): only its calls.
        bool _makingAgain;
        void MakeAgain(int slot, string kind, Func<ulong, FunctionInfo> function)
        {
            var h = _history[slot];
            if (_slotRoots.TryGetValue(slot, out var root))
                ForgetMuted("#" + slot, root);
            _slotRoots.Remove(slot);
            _treeSizes.Remove("#" + slot);
            _treeSlots.Remove(slot);
            var state = _slots[slot] = new SlotState();
            if (h.Events.Count == 0)
                return;
            NoteContributor(kind, slot, h.Generation);
            Touch(kind);
            TreeSlot? treeSlot = null;
            int gap = 0;
            _makingAgain = true;
            try
            {
                for (int i = 0; i < h.Events.Count; i++)
                {
                    for (; gap < h.Gaps.Count && h.Gaps[gap] <= i; gap++)
                        ForgetTreeStack(slot);
                    var e = h.Events[i];
                    var info = Info(e.Function, function, false);
                    ClassifyWait(state, slot, kind, e, info, function);
                    TreeEvent(slot, h.Generation, kind, e, info, function, null, ref treeSlot);
                }
                if (gap < h.Gaps.Count)
                    ForgetTreeStack(slot);
            }
            finally
            {
                _makingAgain = false;
            }
        }
    }
}
