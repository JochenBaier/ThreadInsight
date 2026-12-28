// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using ThreadInsight.Core;

namespace ThreadInsight.Diagram
{
    public sealed partial class ParallelStacksView
    {
        /// <summary>
        /// What an update's page needs that can be made on any thread (the published trees do not change): its nodes by
        /// kind and path (ShowNumbers) and per thread kind a structure revision (Shape). Made once per update on the poll
        /// thread (Index) and kept with the update, for the window to find it.
        /// </summary>
        public sealed class PageIndex
        {
            public Dictionary<(string Kind, string Key), CallTreeNode> Nodes { get; } = new Dictionary<(string Kind, string Key), CallTreeNode>();

            /// <summary>
            /// Per thread kind, a hash of what decides its box's rows and their sizes (step 1 of keeping the
            /// page's boxes): the calls and their order, names, OS / library / not-recorded,
            /// whether a call is before/after main and whether a thread is in it now, a call's share as shown ("· 75 %"),
            /// the loops as drawn, the endpoints, the links (their other end and labels, their counts' digits: the chips'
            /// widths). Not the counts, times and threads' places: those change with every update and are refreshed
            /// without new rows. Equal shapes, the view's own state the same: the box's rows are the same.
            /// </summary>
            public Dictionary<string, long> Shapes { get; } = new Dictionary<string, long>(StringComparer.Ordinal);

            /// <summary>Per thread kind, a hash of its rows' texts that change with the counts: the shares ("· 75 %"), the
            /// loops' repetitions ("×12–14"), the link chips' labels and their counts' digits. Changed with the shape the
            /// same: the box's rows are the same, their texts (and widths) are new.</summary>
            public Dictionary<string, long> Labels { get; } = new Dictionary<string, long>(StringComparer.Ordinal);

            /// <summary>Per thread kind its nodes in the order the shape went through them (its trees, each node before its
            /// calls): the same shape, the same order. A kept box's rows go to this update's nodes by their place in it (not by
            /// id: muted calls and not-recorded rows all have id 0; not by path: hashing 170,000 paths took 0.3 s).</summary>
            public Dictionary<string, List<CallTreeNode>> Order { get; } = new Dictionary<string, List<CallTreeNode>>(StringComparer.Ordinal);

            /// <summary>Per thread kind, per place in Order: the place after its calls (the next call of its caller).</summary>
            public Dictionary<string, int[]> Ends { get; } = new Dictionary<string, int[]>(StringComparer.Ordinal);

            /// <summary>Per thread kind, per place in Order: the first place with the same path (Key). Two calls of a function
            /// in a caller made at different times are two nodes of one path; the counts at the last page are by path (Show),
            /// so by this slot. Made again only when the kind's shape changed (the same shape: the same paths in order).</summary>
            public Dictionary<string, int[]> Slots { get; } = new Dictionary<string, int[]>(StringComparer.Ordinal);

            /// <summary>Per thread kind, per place in Order: a global object's constructor or destructor (IsStaticInit: two
            /// searches in its name, for every call twice at every page).</summary>
            public Dictionary<string, bool[]> StaticInit { get; } = new Dictionary<string, bool[]>(StringComparer.Ordinal);

            /// <summary>Per tree: its root's place in its kind's Order.</summary>
            public Dictionary<ThreadCallTree, int> TreeStart { get; } = new Dictionary<ThreadCallTree, int>();

            /// <summary>The nodes of all trees by id, the last of an id winning (all trees in their order, each node before
            /// its calls): the places kept from earlier updates get this update's nodes (Show).</summary>
            public Dictionary<int, CallTreeNode> LastById { get; } = new Dictionary<int, CallTreeNode>();

            /// <summary>Per thread kind its nodes by id (the last of an id winning, its trees in their order): the names of
            /// the calls its threads are in (BuildKinds; it walked all trees for them on every page).</summary>
            public Dictionary<string, Dictionary<int, CallTreeNode>> KindById { get; } = new Dictionary<string, Dictionary<int, CallTreeNode>>(StringComparer.Ordinal);

            /// <summary>The threads now with their stacks (Threads; per tree an index of its nodes, on every page).</summary>
            internal List<ThreadNow> ThreadsNow { get; set; } = new List<ThreadNow>();

            /// <summary>Its making's time (ms; THREADINSIGHT_PERF has it too).</summary>
            public double Ms { get; internal set; }
        }

        static readonly ConditionalWeakTable<StoryView, PageIndex> s_index = new ConditionalWeakTable<StoryView, PageIndex>();

        /// <summary>An update's index, made once (on the thread that asks first: the poll thread, before the window).</summary>
        public static PageIndex Index(StoryView story) => s_index.GetValue(story, MakeIndex);

        static PageIndex MakeIndex(StoryView story)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var index = new PageIndex();
            using (Perf.Time("poll: page index"))
            {
                // The links by kind and node (as the chips group them: direction, the other thread): which there are (the
                // shape), their labels and the digits of their summed counts (the labels).
                var chips = new Dictionary<(string Kind, int Node, bool Out, string Other), (long Count, long Labels)>();
                foreach (var l in story.CallTreeLinks.Where(l => l.FromThread != l.ToThread))
                {
                    foreach (var (kind, node, isOut, other) in new[] { (l.FromThread, l.FromNode, true, l.ToThread), (l.ToThread, l.ToNode, false, l.FromThread) })
                    {
                        chips.TryGetValue((kind, node, isOut, other), out var chip);
                        chips[(kind, node, isOut, other)] = (chip.Count + l.Count, isOut ? 0 : unchecked(chip.Labels + (l.Label.Length > 0 ? l.Label.GetHashCode() : 0)));
                    }
                }
                var links = new Dictionary<(string Kind, int Node), (long Shape, long Labels)>();
                foreach (var kv in chips)
                {
                    long shape = Mix(kv.Key.Out ? 1 : 2, kv.Key.Other.GetHashCode()), labels = Mix(Mix(shape, kv.Value.Labels), Digits(kv.Value.Count));
                    links.TryGetValue((kv.Key.Kind, kv.Key.Node), out var sum);
                    links[(kv.Key.Kind, kv.Key.Node)] = (unchecked(sum.Shape + shape), unchecked(sum.Labels + labels)); // the same in any order
                }
                foreach (var g in story.CallTrees.Where(t => t.HasTree).GroupBy(t => t.Thread))
                {
                    var trees = g.ToList();
                    var onNow = new HashSet<int>(trees.SelectMany(t => t.PerThread).SelectMany(x => x.Current));
                    bool callbackKind = trees.Any(t => !t.Root.NoFunction && !double.IsNaN(t.Root.AverageMs) && t.Root.Count >= 2);
                    long shape = Mix(17, callbackKind ? 1 : 2), labels = 17;
                    var order = new List<CallTreeNode>();
                    var ends = new List<int>();
                    foreach (var t in trees)
                    {
                        index.TreeStart[t] = order.Count;
                        TreeShape(g.Key, t, onNow, links, index.Nodes, order, ends, ref shape, ref labels);
                    }
                    index.Order[g.Key] = order;
                    index.Ends[g.Key] = ends.ToArray();
                    index.Slots[g.Key] = SlotsOf(g.Key, shape, order);
                    var init = new bool[order.Count];
                    for (int i = 0; i < order.Count; i++)
                        init[i] = IsStaticInit(order[i].Function);
                    index.StaticInit[g.Key] = init;
                    var kindById = new Dictionary<int, CallTreeNode>(order.Count);
                    foreach (var n in order)
                        kindById[n.Id] = n; // the order: as BuildKinds walked them (each tree, each node before its calls)
                    index.KindById[g.Key] = kindById;
                    index.Shapes[g.Key] = shape;
                    index.Labels[g.Key] = labels;
                }
            }
            using (Perf.Time("poll: page index: threads"))
                index.ThreadsNow = Threads(story).ToList();
            using (Perf.Time("poll: page index: by id"))
            {
                var next = new Stack<CallTreeNode>();
                foreach (var t in story.CallTrees.Where(t => t.HasTree))
                {
                    next.Push(t.Root);
                    while (next.Count > 0)
                    {
                        var n = next.Pop();
                        if (n.Id != 0)
                            index.LastById[n.Id] = n;
                        for (int i = n.Calls.Count - 1; i >= 0; i--)
                            next.Push(n.Calls[i]);
                    }
                }
            }
            index.Ms = clock.Elapsed.TotalMilliseconds;
            return index;
        }

        // Nodes as objects (a kept box's old nodes to the new ones), not by their fields.
        sealed class SameNode : IEqualityComparer<CallTreeNode>
        {
            public static readonly SameNode Instance = new SameNode();
            public bool Equals(CallTreeNode? x, CallTreeNode? y) => ReferenceEquals(x, y);
            public int GetHashCode(CallTreeNode n) => RuntimeHelpers.GetHashCode(n);
        }

        // The paths' slots of a kind's order (PageIndex.Slots), kept from the last update while its shape is the same.
        static readonly Dictionary<string, (long Shape, int[] Slots)> s_slots = new Dictionary<string, (long, int[])>(StringComparer.Ordinal);
        static int[] SlotsOf(string kind, long shape, List<CallTreeNode> order)
        {
            lock (s_slots)
            {
                if (s_slots.TryGetValue(kind, out var kept) && kept.Shape == shape && kept.Slots.Length == order.Count)
                    return kept.Slots;
                var first = new Dictionary<string, int>(order.Count, StringComparer.Ordinal);
                var slots = new int[order.Count];
                for (int i = 0; i < order.Count; i++)
                {
                    if (!first.TryGetValue(order[i].Key, out int at))
                        first[order[i].Key] = at = i;
                    slots[i] = at;
                }
                s_slots[kind] = (shape, slots);
                return slots;
            }
        }

        // One tree's shape (its nodes in order, entered and left) and labels; its nodes by key into nodes (as NodesByKey).
        static void TreeShape(string kind, ThreadCallTree t, HashSet<int> onNow, Dictionary<(string Kind, int Node), (long Shape, long Labels)> links,
            Dictionary<(string Kind, string Key), CallTreeNode> nodes, List<CallTreeNode> order, List<int> ends, ref long shape, ref long labels)
        {
            // (node, its next call, before/after main: under the root's [before] / [outside] calls)
            var stack = new List<(CallTreeNode Node, int Next, bool Outside)>();
            var hasNow = new List<bool>();
            var places = new List<int>();
            places.Add(order.Count);
            ends.Add(0);
            stack.Add((t.Root, 0, false));
            hasNow.Add(onNow.Contains(t.Root.Id));
            NodeShape(kind, t.Root, null, links, ref shape, ref labels);
            nodes[(kind, t.Root.Key)] = t.Root;
            order.Add(t.Root);
            string before = t.Thread + "/[before]/", outsideKey = t.Thread + "/[outside]/";
            while (stack.Count > 0)
            {
                int top = stack.Count - 1;
                var (n, next, outside) = stack[top];
                if (next < n.Calls.Count)
                {
                    stack[top] = (n, next + 1, outside);
                    var c = n.Calls[next];
                    bool cBefore = top == 0 && c.Key.StartsWith(before, StringComparison.Ordinal), cAfter = top == 0 && c.Key.StartsWith(outsideKey, StringComparison.Ordinal);
                    bool cOutside = outside || cBefore || cAfter;
                    nodes[(kind, c.Key)] = c;
                    order.Add(c);
                    NodeShape(kind, c, n, links, ref shape, ref labels);
                    shape = Mix(shape, cBefore ? 3 : cAfter ? 8 : cOutside ? 9 : 4); // [before] and [outside]: other paths
                    bool now = onNow.Contains(c.Id);
                    if (now)
                        for (int i = 0; i < hasNow.Count; i++)
                            hasNow[i] = true; // its callers have a thread in them
                    places.Add(order.Count - 1); // added to the order above
                    ends.Add(0);
                    stack.Add((c, 0, cOutside));
                    hasNow.Add(now);
                    continue;
                }
                // Left: whether a thread is in it now decides whether a call before or after main (or a global object's
                // constructor) is in the box.
                bool candidate = outside || IsStaticInit(n.Function);
                shape = Mix(shape, candidate ? (hasNow[top] ? 5 : 6) : 7);
                stack.RemoveAt(top);
                hasNow.RemoveAt(top);
                ends[places[top]] = order.Count; // the place after it and all its calls
                places.RemoveAt(top);
            }
        }

        // What of one call decides its row (as BuildTreeBox and Collapse read it): which rows there are (shape), and their
        // texts that change with the counts (labels: its share, its loop's repetitions, its chips' labels and digits).
        static void NodeShape(string kind, CallTreeNode n, CallTreeNode? caller, Dictionary<(string Kind, int Node), (long Shape, long Labels)> links,
            ref long shape, ref long labels)
        {
            long h = Mix(Mix(shape, n.Id), n.Calls.Count);
            h = Mix(h, n.Function.GetHashCode()); // within this run (FNV over 170,000 names took ~60 ms)
            h = Mix(h, (int)n.Os * 32 + (n.IsLibrary ? 1 : 0) + (n.NoFunction ? 2 : 0) + (n.Unrecorded ? 4 : 0) + (n.Truncated ? 8 : 0));
            h = Mix(h, n.Library.GetHashCode()); // hiding a library reads it
            long l = labels;
            // Its share as shown (BuildTreeBox): made in some of its caller's calls only.
            if (caller != null && caller.SeqCalls >= MinCalls && n.PresentIn > 0)
            {
                double share = Math.Min(1, n.PresentIn / (double)caller.SeqCalls);
                if (share < StepShare)
                    l = Mix(Mix(l, n.Id), ShareText(share).GetHashCode()); // as shown (its rounding)
            }
            // Its loop as drawn: its rows (shape), its repetitions (labels).
            if (n.LoopIds.Count > 0 && n.LoopShare >= MinLoopShare)
            {
                foreach (int id in n.LoopIds)
                    h = Mix(h, id);
                l = Mix(Mix(Mix(Mix(l, n.Id), n.LoopMin), n.LoopMax), n.LoopCut ? 1 : 0); // as LoopLabel shows it
            }
            foreach (var e in n.Endpoints)
                h = Mix(h, e.GetHashCode());
            if (links.TryGetValue((kind, n.Id), out var link))
            {
                h = Mix(h, link.Shape);
                l = Mix(Mix(l, n.Id), link.Labels);
            }
            shape = h;
            labels = l;
        }

        // THREADINSIGHT_VERIFY_SHAPE: per page, each box's shape and labels against its rows as built (which rows: ids, endpoints,
        // loops' rows, chips; their texts): "MISS" where the rows changed and the hash did not (it left something out: a kept
        // box would be stale); "changed for nothing" where a box would be built again for nothing
        // (%TEMP%\threadinsight-verify-shape.log).
        static readonly bool s_verifyShape = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("THREADINSIGHT_VERIFY_SHAPE"));
        readonly Dictionary<string, (long Shape, long Labels, long Rows, long Texts, long View)> _shapeSeen = new Dictionary<string, (long, long, long, long, long)>(StringComparer.Ordinal);

        void VerifyShapes(StoryView story)
        {
            if (!s_verifyShape)
                return;
            var index = Index(story);
            // The view's own state (opened and folded calls, hidden libraries and functions): a change of it is no miss.
            long view = 17;
            foreach (var set in new[] { _expanded, _foldedFrames, _openedChains, _openedFrames, _hiddenLibraries })
                foreach (var k in set.OrderBy(x => x, StringComparer.Ordinal))
                    view = Mix(view, StableHash(k));
            view = Mix(view, OpenAll ? 1 : 2);
            var line = new System.Text.StringBuilder($"{DateTime.Now:HH:mm:ss.fff} index {index.Ms:0} ms |");
            foreach (var b in _boxes.Where(b => b.Tree))
            {
                index.Shapes.TryGetValue(b.Kind, out long shape);
                index.Labels.TryGetValue(b.Kind, out long labels);
                // Its rows as built: which (ids, endpoints, loops' rows, the chips there are) and their texts.
                long rows = 17, texts = 17;
                foreach (var (i, leaf) in b.AllRows ?? b.Rows)
                {
                    rows = Mix(rows, leaf == null ? -1 : Mix(leaf.Node.Id, leaf.Head?.Id ?? 0));
                    texts = Mix(texts, leaf == null ? -1 : StableHash(leaf.Label));
                    foreach (var (name, input) in leaf?.Io ?? Array.Empty<(string, bool)>())
                        rows = Mix(rows, StableHash(name) + (input ? 1 : 0));
                }
                foreach (var (first, last, label, depth) in b.Loops)
                {
                    rows = Mix(Mix(Mix(rows, first), last), depth);
                    texts = Mix(texts, StableHash(label));
                }
                for (int r = 0; r < b.Rows.Count; r++)
                    foreach (var c in RowLinks(b, b.Rows[r].Index, b.Rows[r].Leaf))
                    {
                        rows = Mix(Mix(rows, c.Out ? 1 : 2), StableHash(c.Thread));
                        texts = Mix(texts, StableHash(WidestDigits(ChipText(c))));
                    }
                string what;
                if (!_shapeSeen.TryGetValue(b.Key, out var before))
                    what = "new";
                else if (before.View != view)
                    what = "view changed";
                else
                {
                    string Part(string name, bool hashSame, bool builtSame) =>
                        hashSame ? (builtSame ? "" : $" {name} MISS") : (builtSame ? $" {name} changed for nothing" : $" {name} changed");
                    // The texts only when the rows are the same (new rows have new texts: the box is built again anyway).
                    what = (Part("rows", before.Shape == shape, before.Rows == rows) +
                        (before.Rows == rows ? Part("texts", before.Labels == labels, before.Texts == texts) : "")).Trim();
                    if (what.Length == 0)
                        what = "same";
                }
                _shapeSeen[b.Key] = (shape, labels, rows, texts, view);
                line.Append($" {b.Key}: {what};");
            }
            try
            {
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "threadinsight-verify-shape.log"), line + Environment.NewLine);
            }
            catch (System.IO.IOException)
            {
            }
        }

        static long Mix(long h, long v) => unchecked((h ^ v) * 1099511628211L + (long)0x9E3779B97F4A7C15UL);

        static int Digits(long v) => v <= 0 ? 1 : (int)Math.Floor(Math.Log10(v)) + 1;

        // A string's hash, the same in every run (string.GetHashCode is not; FNV-1a).
        static long StableHash(string s)
        {
            unchecked
            {
                long h = (long)14695981039346656037UL;
                foreach (char ch in s)
                    h = (h ^ ch) * 1099511628211L;
                return h;
            }
        }

        // ---- Step 2: a kind's box kept from the last page while its shape is the same ----

        // The last page's boxes of the kinds (their whole tree; not own boxes), by key.
        Dictionary<string, Box> _keptBoxes = new Dictionary<string, Box>(StringComparer.Ordinal);
        int _keptCount;
        static readonly bool s_noKeep = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("THREADINSIGHT_NO_KEEP"));
        static readonly bool s_verifyKeep = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("THREADINSIGHT_VERIFY_KEEP"));

        // The functions and classes hidden everywhere (BuildTreeBox leaves them out): a box built with others is not kept.
        long HiddenFunctionsHash()
        {
            long h = 0;
            foreach (var hidden in _hiddenFunctions)
                h = unchecked(h + Mix(19, (long)hidden.Value.Id) + Mix(23, StringComparer.Ordinal.GetHashCode(hidden.Key)));
            foreach (var cls in _hiddenClasses)
                h = unchecked(h + Mix(29, StringComparer.Ordinal.GetHashCode(cls)));
            return h;
        }

        // What a box was built from, for keeping it on the next page.
        void MarkBuilt(Box box, StoryView story)
        {
            var index = Index(story);
            index.Shapes.TryGetValue(box.Kind, out box.Shape);
            index.Labels.TryGetValue(box.Kind, out box.LabelsHash);
            box.HiddenFunctions = HiddenFunctionsHash();
            box.OrderCount = -1;
            if (box.OwnFrom != null || box.TreeNodes == null || !index.Order.TryGetValue(box.Kind, out var order))
                return;
            // Each of its nodes' place in the kind's order (a node not in it: the box is not kept).
            var at = new Dictionary<CallTreeNode, int>(order.Count, SameNode.Instance);
            for (int i = 0; i < order.Count; i++)
                at[order[i]] = i;
            int Of(CallTreeNode n) => at.TryGetValue(n, out int i) ? i : -1;
            box.FrameOrd = Of(box.Frames[0]);
            box.TreeOrds = box.TreeNodes.Select(kv => (kv.Key, Of(kv.Value))).ToList();
            bool all = box.FrameOrd >= 0 && box.TreeOrds.TrueForAll(x => x.Item2 >= 0);
            foreach (var (_, leaf) in box.Rows)
                if (leaf != null)
                {
                    leaf.NodeOrd = Of(leaf.Node);
                    leaf.HeadOrd = leaf.Head != null ? Of(leaf.Head) : -1;
                    var chainOrd = leaf.Chain.Count == 0 ? Array.Empty<int>() : new int[leaf.Chain.Count];
                    for (int i = 0; i < chainOrd.Length; i++)
                        chainOrd[i] = Of(leaf.Chain[i]);
                    leaf.ChainOrd = chainOrd;
                    leaf.CallerOrd = leaf.Head != null && box.TreeParent!.TryGetValue(leaf.Head.Id, out int parentId) && box.TreeNodes.TryGetValue(parentId, out var caller) ? Of(caller) : -1;
                    all &= leaf.NodeOrd >= 0 && (leaf.Head == null || leaf.HeadOrd >= 0) && Array.TrueForAll(leaf.ChainOrd, x => x >= 0);
                }
            if (all)
                box.OrderCount = order.Count;
            box.ChipLeaves.Clear();
            box.FrameChips = ChipsShown(box, 0, null);
            foreach (var (index2, leaf) in box.Rows)
                if (leaf != null)
                {
                    leaf.ChipsKnown = true;
                    if ((leaf.ChipsShown = ChipsShown(box, index2, leaf)) != null)
                        box.ChipLeaves.Add((index2, leaf));
                }
        }

        // A row's link chips as they are measured (WidestDigits: the digits' count, not the digits), null: none.
        string? ChipsShown(Box b, int index, Leaf? leaf)
        {
            var links = RowLinks(b, index, leaf);
            return links.Count == 0 ? null : string.Join("|", links.Select(c => WidestDigits(ChipText(c))));
        }

        /// <summary>
        /// The kind's box of the last page, when its shape is the same (its rows the same; step 2 of keeping boxes): not built again (BuildTreeBox), nor folded again (Layout: Collapse) nor measured (unless its texts
        /// changed). Its rows go to this update's nodes (by id), what changes with every update made again as BuildTreeBox
        /// makes it: the threads at its rows and at its frame, when its rows were last called, the shares in their labels,
        /// the loops' repetitions. Null: built anew.
        /// </summary>
        Box? KeepBox(string kind, List<Place> kindPlaces, StoryView story)
        {
            if (s_noKeep || !_keptBoxes.TryGetValue("tree:" + kind, out var b) || b.AllRows == null || b.TreeNodes == null || b.TreeParent == null || b.Frames.Count != 1)
                return null;
            Box? No(string why) // THREADINSIGHT_PERF: why its rows were built anew
            {
                Perf.Count("keep: not kept (rows): " + why, b.AllRows.Count);
                return null;
            }
            if (b.FoldVersion != _foldVersion)
                return No("folds changed");
            var index = Index(story); // made on the poll thread (Offer)
            if (!index.Shapes.TryGetValue(kind, out long shape) || shape != b.Shape)
                return No("shape");
            if (b.HiddenFunctions != HiddenFunctionsHash())
                return No("hidden functions");
            // Its calls: this update's nodes (the same ids: the same shape; a muted call's id 0 and an id of two nodes: by
            // its path). All found first (one not found: the box is built anew), then set: two passes, no list of them (a
            // dictionary of 400,000 nodes took longer than the box saves).
            long partAt = Perf.Now;
            void Part(string name)
            {
                Perf.AddTicks("keep: " + name, Perf.Now - partAt);
                partAt = Perf.Now;
            }
            // Its calls: this update's nodes at the same places of the kind's order (the same shape: the same order; the
            // same ids checked). One not the same: the box is built anew.
            if (b.OrderCount < 0 || !index.Order.TryGetValue(kind, out var order) || order.Count != b.OrderCount)
                return No("order");
            bool Same(int ord, CallTreeNode old) => ord >= 0 && ord < order.Count && order[ord].Id == old.Id;
            // Checked: its frame, its first and last row and every 64th (the shape has every id in this order; a check of
            // all 170,000 rows was a pass over memory of its own, 40 ms a page). One not the same: built anew.
            var allRows = b.AllRows;
            bool Checked(Leaf leaf)
            {
                if (!Same(leaf.NodeOrd, leaf.Node) || leaf.Head != null && !Same(leaf.HeadOrd, leaf.Head) || leaf.ChainOrd.Length != leaf.Chain.Count)
                    return false;
                for (int i = 0; i < leaf.Chain.Count; i++)
                    if (!Same(leaf.ChainOrd[i], leaf.Chain[i]))
                        return false;
                return true;
            }
            for (int r = 0; r < allRows.Count; r += r == allRows.Count - 1 ? 1 : Math.Max(1, Math.Min(64, allRows.Count - 1 - r)))
                if (allRows[r].Leaf is Leaf sample && !Checked(sample))
                    return No("ids");
            if (!Same(b.FrameOrd, b.Frames[0]) || b.TreeOrds.Count != b.TreeNodes.Count)
                return No("ids");
            Part("found");
            b.Frames[0] = order[b.FrameOrd];
            foreach (var (id, ord) in b.TreeOrds)
                b.TreeNodes[id] = order[ord];
            Part("rebound");
            // Its threads now (as BuildTreeBox).
            b.Places = kindPlaces;
            b.Threads = kindPlaces.SelectMany(p => p.Now).ToList();
            b.Average = kindPlaces.Sum(p => p.Average);
            b.LastSeen = kindPlaces.Max(p => p.LastSeen);
            b.Outside = null; // the threads outside the recorded code: Show again
            var atNode = new Dictionary<int, List<ThreadNow>>();
            foreach (var t in b.Threads.Where(t => t.Frames.Count > 0))
            {
                if (!atNode.TryGetValue(t.Frames[t.Frames.Count - 1].Id, out var list))
                    atNode[t.Frames[t.Frames.Count - 1].Id] = list = new List<ThreadNow>();
                list.Add(t);
            }
            foreach (var list in atNode.Values)
                list.Sort((x, y) => x.Id.CompareTo(y.Id));
            List<ThreadNow> At(CallTreeNode n) => atNode.TryGetValue(n.Id, out var l) ? l.ToList() : new List<ThreadNow>();
            b.EndingAt[0] = At(b.Frames[0]);
            b.EndsAt[0] = b.EndingAt[0].Count > 0;
            b.Ending.Clear();
            b.Ending.AddRange(b.Threads.Where(t => t.Frames.Count > 0).OrderBy(t => t.Id));
            // Its rows: their threads (a list made only where there are some), when last called, their shares (the label made
            // again only when the share shown changed: its width kept).
            Part("threads");
            var buildTime = b.KeptAt = DateTime.Now;
            bool textsChanged = false;
            foreach (var (_, leaf) in b.AllRows)
            {
                if (leaf == null)
                    continue;
                // Its nodes: this update's (in this pass: one pass over the rows).
                leaf.Node = order[leaf.NodeOrd];
                if (leaf.Head != null)
                    leaf.Head = order[leaf.HeadOrd];
                for (int i = 0; i < leaf.Chain.Count; i++)
                    leaf.Chain[i] = order[leaf.ChainOrd[i]];
                if (leaf.Head == null)
                    continue;
                var n = leaf.Head;
                var node = leaf.Node;
                bool atHead = atNode.ContainsKey(n.Id), atLeaf = node != n && atNode.ContainsKey(node.Id);
                if (atHead || atLeaf)
                {
                    leaf.Threads = At(n);
                    if (node != n)
                        leaf.Threads.AddRange(At(node));
                }
                else if (leaf.Threads.Count > 0)
                    leaf.Threads = new List<ThreadNow>();
                leaf.LastSeen = double.IsNaN(node.LastAgoMs) ? DateTime.MinValue : buildTime.AddMilliseconds(-node.LastAgoMs);
                double share = double.NaN;
                var caller = leaf.CallerOrd >= 0 ? order[leaf.CallerOrd] : null; // its caller (TreeParent, by its place)
                if (caller != null && caller.SeqCalls >= MinCalls && n.PresentIn > 0)
                {
                    share = Math.Min(1, n.PresentIn / (double)caller.SeqCalls);
                    if (share >= StepShare)
                        share = double.NaN;
                }
                // As shown (ShareText, its own rounding): a text only for the rows whose share changed.
                if (share.Equals(leaf.Share))
                    continue;
                string? shown = double.IsNaN(share) ? null : ShareText(share);
                if (shown != (double.IsNaN(leaf.Share) ? null : ShareText(leaf.Share)))
                {
                    string label = FrameName(n) + (node != n ? " → " + FrameName(node) : "");
                    string text = shown == null ? label : label + $"  · {shown}";
                    if (leaf.SelfStart != null)
                        text += "  · " + leaf.SelfStart;
                    leaf.Label = text;
                    leaf.Bare = shown == null ? null : label; // its share measured apart (LeafLabelWidth)
                    leaf.Full = shown == null ? null : label + $"\nin {shown} of the calls of {ViewText.Short(caller!.Function)}";
                    textsChanged = true;
                }
                leaf.Share = share;
            }
            Part("rows");
            // The link chips of the rows with links now or before (their counts summed over a row's calls, their labels:
            // not told by the labels' hash).
            foreach (var (index2, leaf) in b.ChipLeaves)
                {
                    string? chips = ChipsShown(b, index2, leaf);
                    if (chips != leaf.ChipsShown)
                    {
                        leaf.ChipsShown = chips;
                        textsChanged = true;
                    }
                }
            string? frameChips = ChipsShown(b, 0, null); // its frame row's (no leaf)
            if (frameChips != b.FrameChips)
            {
                b.FrameChips = frameChips;
                textsChanged = true;
            }
            Part("chips");
            // The loops' repetitions.
            if (b.AllLoops != null && b.LoopOwners.Count == b.AllLoops.Count)
                for (int i = 0; i < b.AllLoops.Count; i++)
                    if (b.TreeNodes.TryGetValue(b.LoopOwners[i], out var owner))
                    {
                        var (first, last, label, depth) = b.AllLoops[i];
                        string now = LoopLabel(owner);
                        if (now != label)
                        {
                            b.AllLoops[i] = (first, last, now, depth);
                            textsChanged = true;
                        }
                    }
            Part("loops");
            index.Labels.TryGetValue(kind, out long labels);
            b.TextsChanged = textsChanged || labels != b.LabelsHash; // chips: by the hash (their texts are made when drawn)
            b.LabelsHash = labels;
            b.Kept = b.WasKept = true;
            b.KeptPlaces = kindPlaces.ToList();
            _keptCount++;
            _boxes.Add(b);
            return b;
        }

        // THREADINSIGHT_VERIFY_KEEP: each kept box against the same box built and folded anew from the same update (its rows,
        // labels, threads, folds, loops), differences in %TEMP%\threadinsight-verify-keep.log.
        void VerifyKeep(StoryView story)
        {
            if (!s_verifyKeep)
                return;
            var log = new System.Text.StringBuilder();
            foreach (var b in _boxes.Where(x => x.KeptPlaces != null).ToList())
            {
                var places = b.KeptPlaces!;
                b.KeptPlaces = null;
                var fresh = BuildTreeBox(b.Kind, places, story);
                if (fresh == null)
                {
                    log.Append($" {b.Key}: built anew: none;");
                    continue;
                }
                _boxes.Remove(fresh);
                fresh.Outside = b.Outside;
                Collapse(fresh);
                var diffs = new List<string>();
                void Diff(string what)
                {
                    if (diffs.Count < 12)
                        diffs.Add(what);
                }
                string Ids(IEnumerable<ThreadNow> threads) => string.Join(",", threads.Select(t => t.Id).OrderBy(x => x));
                var all = b.AllRows!;
                var fall = fresh.AllRows!;
                double slack = (DateTime.Now - b.KeptAt).TotalSeconds + 1;
                if (all.Count != fall.Count)
                    Diff($"all rows {all.Count} kept, {fall.Count} anew");
                for (int r = 0; r < Math.Min(all.Count, fall.Count); r++)
                {
                    var (k, f) = (all[r].Leaf, fall[r].Leaf);
                    if (k == null || f == null)
                    {
                        if ((k == null) != (f == null))
                            Diff($"row {r}: a frame row in one only");
                        continue;
                    }
                    if (k.Node.Id != f.Node.Id || k.Head?.Id != f.Head?.Id)
                        Diff($"row {r}: node {k.Node.Id}/{f.Node.Id}");
                    if (k.Label != f.Label)
                        Diff($"row {r}: label '{k.Label}' / '{f.Label}'");
                    if (k.Full != f.Full)
                        Diff($"row {r}: full text");
                    if (Ids(k.Threads) != Ids(f.Threads))
                        Diff($"row {r}: threads {Ids(k.Threads)} / {Ids(f.Threads)}");
                    if (Math.Abs((k.LastSeen - f.LastSeen).TotalSeconds) > slack) // both "now - ago", made that far apart
                        Diff($"row {r}: last seen {k.LastSeen:HH:mm:ss} / {f.LastSeen:HH:mm:ss}");
                }
                if (b.Rows.Count != fresh.Rows.Count)
                    Diff($"shown rows {b.Rows.Count} kept, {fresh.Rows.Count} anew");
                else
                    for (int i = 0; i < b.Rows.Count; i++)
                    {
                        if ((b.Rows[i].Leaf?.Node.Id ?? -1) != (fresh.Rows[i].Leaf?.Node.Id ?? -1))
                            Diff($"shown row {i}: another row");
                        if (b.Toggle[i] != fresh.Toggle[i] || b.HiddenIn[i] != fresh.HiddenIn[i] || b.MoreCount[i] != fresh.MoreCount[i] || b.Nest[i] != fresh.Nest[i] || b.LinksIn[i] != fresh.LinksIn[i])
                            Diff($"shown row {i}: fold/nest/links");
                        if (Ids(b.Inside[i]) != Ids(fresh.Inside[i]))
                            Diff($"shown row {i}: threads inside {Ids(b.Inside[i])} / {Ids(fresh.Inside[i])}");
                    }
                // What Collapse makes besides (their folds' counts, slots, merges, call lines) and the measured width.
                if (b.Rows.Count == fresh.Rows.Count)
                {
                    if (!b.OpenAdds.SequenceEqual(fresh.OpenAdds) || !b.HiddenNote.SequenceEqual(fresh.HiddenNote))
                        Diff("open adds / hidden notes");
                    if (!b.SlotOf.SequenceEqual(fresh.SlotOf))
                        Diff("slots");
                    if (!b.MergedRows.Select(x => x == null ? "" : string.Join(",", x)).SequenceEqual(fresh.MergedRows.Select(x => x == null ? "" : string.Join(",", x))))
                        Diff("merged rows");
                    if (!b.Column.SequenceEqual(fresh.Column) || !b.RingColumn.SequenceEqual(fresh.RingColumn) || !b.CallerOf.SequenceEqual(fresh.CallerOf))
                        Diff("call lines");
                    double dpi = Dpi(), columns = CountColumns + 6;
                    double kept = RowsWidthOf(b, columns, dpi), anew = RowsWidthOf(fresh, columns, dpi);
                    if (Math.Abs(kept - anew) > 0.01 || Math.Abs(b.RowsWidth - anew) > 0.01)
                        Diff($"widest row {b.RowsWidth:0.0} measured, {kept:0.0} kept now, {anew:0.0} anew");
                }
                string Loops(Box x) => string.Join(" ", x.Loops.Select(l => $"{l.First}-{l.Last}:{l.Label}"));
                if (Loops(b) != Loops(fresh))
                    Diff("loops: " + Loops(b) + " / " + Loops(fresh));
                if (Ids(b.Ending) != Ids(fresh.Ending) || Ids(b.EndingAt[0]) != Ids(fresh.EndingAt[0]))
                    Diff("threads at its frame");
                log.Append($" {b.Key}: {(diffs.Count == 0 ? "same" : "DIFFERENT: " + string.Join("; ", diffs))};");
            }
            if (log.Length == 0)
                return;
            try
            {
                System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "threadinsight-verify-keep.log"),
                    $"{DateTime.Now:HH:mm:ss.fff}{log}{Environment.NewLine}");
            }
            catch (System.IO.IOException)
            {
            }
        }
    }
}
