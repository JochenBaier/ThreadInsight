// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace ThreadInsight.Core
{
    /// <summary>
    /// Answers kept within one Process: lookups keyed by a thread kind's name hash that name on every call
    /// (MariaDB's 20 million events: 5.8 million KnownCall and 3.4 million _byCall lookups). By the kind's string instance
    /// (a kind's events come with one instance), so a different instance of the same name only misses; emptied after each
    /// Process (the call graph, and the kinds' roots, change only between them).
    /// </summary>
    internal sealed partial class StoryBuilder
    {
        const int MemoBits = 12;

        static int MemoIndex(string kind, ulong a, ulong b) =>
            (int)(((a * 0x9E3779B97F4A7C15UL) ^ (b * 0xC2B2AE3D27D4EB4FUL) ^ ((ulong)(uint)RuntimeHelpers.GetHashCode(kind) * 0x165667B19E3779F9UL)) >> (64 - MemoBits));

        // KnownCall (the call graph: does this caller call this function in the kind?).
        readonly string?[] _knownKinds = new string?[1 << MemoBits];
        readonly ulong[] _knownCallers = new ulong[1 << MemoBits], _knownCallees = new ulong[1 << MemoBits];
        readonly bool[] _knownAnswers = new bool[1 << MemoBits];

        bool KnownCallKept(string kind, ulong caller, ulong callee)
        {
            int i = MemoIndex(kind, caller, callee);
            if (ReferenceEquals(_knownKinds[i], kind) && _knownCallers[i] == caller && _knownCallees[i] == callee)
                return _knownAnswers[i];
            _evCounts[3]++;
            bool known = KnownCall!(kind, caller, callee);
            _knownKinds[i] = kind;
            _knownCallers[i] = caller;
            _knownCallees[i] = callee;
            _knownAnswers[i] = known;
            return known;
        }

        // _byCall's lists (a call's nodes by kind, function and depth): within a Process keys are only added and a key's
        // list stays the same list (ForgetKind runs before the events), so a list found is kept; none found is asked again.
        readonly string?[] _byCallKinds = new string?[1 << MemoBits];
        readonly ulong[] _byCallFunctions = new ulong[1 << MemoBits];
        readonly int[] _byCallDepths = new int[1 << MemoBits];
        readonly List<TreeNode>?[] _byCallLists = new List<TreeNode>?[1 << MemoBits];

        List<TreeNode>? ByCall(string kind, ulong function, int depth)
        {
            int i = MemoIndex(kind, function, (ulong)depth);
            if (ReferenceEquals(_byCallKinds[i], kind) && _byCallFunctions[i] == function && _byCallDepths[i] == depth)
                return _byCallLists[i];
            _evCounts[5]++;
            if (!_byCall.TryGetValue((kind, function, depth), out var seen))
                return null;
            _byCallKinds[i] = kind;
            _byCallFunctions[i] = function;
            _byCallDepths[i] = depth;
            _byCallLists[i] = seen;
            return seen;
        }

        // The last kind's root (TreeRoot: a dictionary by the kind's name).
        string? _rootKind;
        TreeNode? _rootOfKind;

        TreeNode RootOf(string kind)
        {
            if (!ReferenceEquals(kind, _rootKind))
            {
                _rootOfKind = TreeRoot(kind);
                _rootKind = kind;
            }
            return _rootOfKind!;
        }

        // After a Process, and when a kind is forgotten.
        void ForgetKept()
        {
            Array.Clear(_knownKinds, 0, _knownKinds.Length);
            Array.Clear(_byCallKinds, 0, _byCallKinds.Length);
            Array.Clear(_byCallLists, 0, _byCallLists.Length);
            _rootKind = null;
            _rootOfKind = null;
        }
    }
}
