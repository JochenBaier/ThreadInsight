// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    // The start-up code of threads that run nothing else: the global objects of a DLL that a program without ThreadInsight of
    // its own loads (LoadLibrary). Such a thread has no kind (nothing to name it after), so no call tree and no box; its calls
    // were counted and left out, and "Static initialization" stayed empty.
    internal sealed partial class StoryBuilder
    {
        TreeNode? _startup;     // all such threads' calls together, by path
        int _startupNodes;
        List<CallTreeNode>? _startupCalls; // as given out last (the same until a call or a name comes)
        long _startupNames;
        // The calls a thread was in when its events were given up (an initializer that takes seconds), the outermost first: what
        // it calls later and its return belong to them (ContinueStartup).
        readonly Dictionary<(int Slot, uint Generation), List<(TreeNode? Node, ulong Function, int Depth, ulong Start)>> _startupOpen =
            new Dictionary<(int, uint), List<(TreeNode?, ulong, int, ulong)>>();

        // Events that got no kind, all of them start-up code (OnlyStartup). thread: whose, if more of it can come.
        void KeepStartup(List<RawEvent> events, List<int> gaps, Func<ulong, FunctionInfo> function, (int Slot, uint Generation)? thread)
        {
            _startup ??= new TreeNode(++_nextNodeId, "", 0, null, -1);
            if (thread == null || !_startupOpen.TryGetValue(thread.Value, out var stack))
                stack = new List<(TreeNode? Node, ulong Function, int Depth, ulong Start)>(); // no node: no room for it
            int gap = 0;
            for (int i = 0; i < events.Count; i++)
            {
                for (; gap < gaps.Count && gaps[gap] <= i; gap++)
                    stack.Clear(); // calls lost: what comes after them is not inside the calls before
                var e = events[i];
                if (e.IsNewThread)
                    continue;
                var info = function(e.Function);
                if (info.Os == OsKind.ApcRun || info.Os == OsKind.PoolRun)
                    continue; // marks, no calls
                while (stack.Count > 0 && (e.IsExit ? stack[stack.Count - 1].Depth > e.Depth : stack[stack.Count - 1].Depth >= e.Depth))
                    stack.RemoveAt(stack.Count - 1);
                if (e.IsExit)
                {
                    if (stack.Count > 0 && stack[stack.Count - 1] is var (ended, called, depth, start) && depth == e.Depth && called == e.Function)
                    {
                        stack.RemoveAt(stack.Count - 1);
                        if (ended != null)
                        {
                            ended.Completed++;
                            ended.Ticks += e.Tsc > start ? e.Tsc - start : 0;
                        }
                    }
                    continue;
                }
                var parent = stack.Count > 0 ? stack[stack.Count - 1].Node : _startup;
                var node = parent?.Child(e.Function);
                if (parent != null && node == null && _startupNodes < MaxTreeNodes)
                {
                    parent.AddChild(node = new TreeNode(++_nextNodeId, "", e.Function, parent, e.Depth));
                    _startupNodes++;
                }
                stack.Add((node, e.Function, e.Depth, e.Tsc));
                if (node == null)
                    continue;
                node.Count++;
                if ((OsKinds.IsInput(info.Os) || OsKinds.IsOutput(info.Os)) && e.Object != 0 && HandleOfAt(e.Object, e.Tsc) is OsHandle used)
                {
                    node.Ends ??= new List<string>();
                    if (node.Ends.Count < MaxEnds && !node.Ends.Contains(used.Endpoint))
                        node.Ends.Add(used.Endpoint);
                }
            }
            _startupCalls = null;
            if (thread == null)
                return;
            if (stack.Count > 0 && gap == gaps.Count) // no gap after the last event
                _startupOpen[thread.Value] = stack;
            else
                _startupOpen.Remove(thread.Value);
        }

        // Start-up code that ran longer than its events were held: the calls made in it since and its return are taken out of the
        // batch to it. In the thread's own events, once it has a kind, they made a second entry of the initializer, both without
        // its time; without a kind they were left out.
        IReadOnlyList<SlotEvents> ContinueStartup(IReadOnlyList<SlotEvents> batch, Func<ulong, FunctionInfo> function)
        {
            if (_startupOpen.Count == 0)
                return batch;
            var result = new List<SlotEvents>(batch.Count);
            foreach (var read in batch)
            {
                var thread = (read.Slot, read.Generation);
                if (!_startupOpen.TryGetValue(thread, out var open) || read.Events.Length == 0 && read.Lost == 0)
                {
                    result.Add(read);
                    continue;
                }
                int depth = open[0].Depth, inside = 0;
                bool over = read.Lost > 0; // calls lost: not known where it is now
                while (!over && inside < read.Events.Length)
                {
                    var e = read.Events[inside];
                    over = e.IsNewThread || (e.IsExit ? e.Depth < depth : e.Depth <= depth); // it returned, not seen
                    if (over)
                        break;
                    inside++;
                    over = e.IsExit && e.Depth == depth;
                }
                if (inside > 0)
                {
                    var events = new List<RawEvent>(new ArraySegment<RawEvent>(read.Events, 0, inside));
                    StartupOnlyEvents += (ulong)inside;
                    KeepStartup(events, NoGaps, function, thread);
                    NoteSignalsOf(read.Slot, read.Generation, events, NoGaps, function, false);
                    _newestEvent = Math.Max(_newestEvent, events[inside - 1].Tsc);
                }
                if (over)
                    _startupOpen.Remove(thread);
                result.Add(inside == 0 ? read : new SlotEvents(read.Slot, read.ThreadId, read.Events.Skip(inside).ToArray(), 0, read.Generation, read.ThreadGeneration));
            }
            return result;
        }
        static readonly List<int> NoGaps = new List<int>();

        /// <summary>The start-up code of threads that ran nothing else (StoryView.StartupCalls).</summary>
        public IReadOnlyList<CallTreeNode> StartupCalls(Func<ulong, FunctionInfo> function)
        {
            if (_startup == null)
                return Array.Empty<CallTreeNode>();
            if (_startupCalls != null && _startupNames == FunctionInfo.Revision)
                return _startupCalls;
            _startupNames = FunctionInfo.Revision; // before: a name found meanwhile counts for the next time
            CallTreeNode Copy(TreeNode n, string above)
            {
                var info = function(n.Function);
                string key = above + "/" + info.Display;
                bool own = info.Os == OsKind.None;
                return new CallTreeNode
                {
                    Id = n.Id, Depth = n.Depth, Function = info.Display, FunctionId = n.Function, SourceIdentity = info.SourceIdentity, Class = info.Class,
                    Key = key, Count = n.Count, Returned = n.Completed > 0,
                    AverageMs = n.Completed > 0 ? Ms(n.Ticks) / n.Completed : double.NaN,
                    IsLibrary = info.IsLibrary, Library = own ? info.LibraryName : "", Module = own ? info.Module : "",
                    SourceFile = info.SourceFile, SourceLine = info.SourceLine, Os = info.Os,
                    Endpoints = n.Ends?.ToList() ?? (IReadOnlyList<string>)Array.Empty<string>(),
                    Calls = n.Children.Select(c => Copy(c, key)).ToList(),
                };
            }
            return _startupCalls = _startup.Children.Select(c => Copy(c, "[startup]")).ToList();
        }
    }
}
