// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    /// <summary>Who holds the locks (lock address -> thread id), and between which moments that was read (time stamp counter;
    /// 0: not known).</summary>
    public readonly struct LockOwners
    {
        public LockOwners(IReadOnlyDictionary<ulong, uint> owner, ulong from, ulong to) => (Owner, From, To) = (owner, from, to);
        public IReadOnlyDictionary<ulong, uint> Owner { get; }
        public ulong From { get; }
        public ulong To { get; }
    }

    // Which thread waits for which, once per page: stuck threads, deadlocks, and the chain shown for each.
    //
    // Each waiting thread waits for one thread at most here: the owner of the lock it waits for, or the thread that usually
    // ends its wait if only one can be meant. Several can (a pool's workers): none of them. One was picked, the one that waits
    // longest, and a client waiting for an answer that the pool's other worker was computing made a "deadlock" with the idle
    // one.
    //
    // "Deadlock" is a proof, not a guess (Held): each thread of the circle waits for a lock, and the lock's owner was read
    // while that owner was in its own wait already, a wait it is in still. A thread in a wait releases nothing, so it has the
    // lock still. That a wait went on is known once all rings are read up to after the owner's read (_allReadTo), not by the
    // page's moment: the wait's end can be in a ring that was not read yet ("deadlock" for one page,
    // the viewer was behind). A circle with a step that is not proven (the usual waker of an event, or the viewer has not come
    // to the owner's read yet) is "probably" one, and only of waits far longer than usual.
    internal sealed partial class StoryBuilder
    {
        LockOwners _lockOwners = new LockOwners(new Dictionary<ulong, uint>(), 0, 0);
        public void SetLockOwners(LockOwners owners) => _lockOwners = owners;

        /// <summary>The critical sections threads wait for now: their owners are read from the program (OsBlock).</summary>
        public IReadOnlyCollection<ulong> SectionsWaitedFor(Func<ulong, FunctionInfo> function)
        {
            var sections = new HashSet<ulong>();
            foreach (int slot in _treeSlots.Keys)
                if (WaitNow(slot, function) is TreeFrame wait && wait.Object != 0 && function(wait.Node.Function).Method == "EnterCriticalSection")
                    sections.Add(wait.Object);
            return sections;
        }

        // A lock wait and the owner read for it. Held: read at this moment, in the wait, and the wait went on after it.
        readonly struct LockWait
        {
            public LockWait(ulong start, ulong locked, uint owner, ulong from, ulong to, ulong held) =>
                (Start, Lock, Owner, From, To, Held) = (start, locked, owner, from, to, held);
            public readonly ulong Start, Lock, From, To, Held;
            public readonly uint Owner;
        }
        Dictionary<int, LockWait> _lockWaits = new Dictionary<int, LockWait>(); // per slot, of the last page
        // How long after the owner's read all rings must be read for the wait to have gone on after it: a thread that just got
        // the lock is its owner a moment before its event says so.
        const double HeldMargin = 0.1; // seconds

        // A thread in a wait now.
        sealed class Waiter
        {
            public int Slot;
            public string Kind = "";
            public TreeFrame Wait = null!;
            public FunctionInfo Info = null!;
            public bool Overdue;
            public bool Mutex;              // waits for a Win32 mutex (its owner from the events: MutexOwners)
            public uint Owner;              // a lock's owner, 0: not known
            public ulong Held;              // ... proven (LockWait.Held), 0: not
            public bool WakerKnown;         // Waker and the candidates are looked up
            public UsualWaker? Waker;
            public List<int>? Candidates;   // the threads of the waker's kind
            public int Next = -1;           // the thread (slot) it waits for; -1: not known which, or none
            public bool Stuck, InCycle, Blocked; // Blocked: waits for a deadlock without being in it
            public bool Sure;               // the deadlock is proven (and the way to it)
            public int Visited, Place;      // 1: on the way being followed, 2: done
            public int Reach = 1;           // the threads of its chain, itself too
        }
        Dictionary<int, Waiter> _waiters = new Dictionary<int, Waiter>();
        Dictionary<int, string> _waitKinds = new Dictionary<int, string>(); // the threads there now: slot -> kind
        Dictionary<string, List<int>>? _slotsOfKind;
        Dictionary<int, UsualWaker>? _usualWakers; // per wait's node

        void BuildWaitGraph(ulong now, ulong readTsc, Dictionary<int, string> slotKinds, Dictionary<int, uint> threadIds, Func<ulong, FunctionInfo> function)
        {
            _waitKinds = slotKinds.Where(s => !threadIds.TryGetValue(s.Key, out uint id) || id != 0).ToDictionary(s => s.Key, s => s.Value);
            _slotsOfKind = null;
            _usualWakers = null;
            _waiters = new Dictionary<int, Waiter>();
            var lockWaits = new Dictionary<int, LockWait>();
            foreach (var (slot, kind) in _waitKinds.Select(s => (s.Key, s.Value)))
                if (WaitNow(slot, function) is TreeFrame wait)
                {
                    var w = _waiters[slot] = new Waiter { Slot = slot, Kind = kind, Wait = wait, Info = function(wait.Node.Function) };
                    w.Overdue = IsOverdue(wait, w.Info.Os, now);
                    if (w.Info.Os == OsKind.Lock)
                        FindOwner(w, Math.Min(readTsc, _allReadTo), lockWaits);
                    // A mutex whose owner is not known (not seen taken, its events lost): who usually ends the wait, as before.
                    else if (MutexOwnerOf(wait, w.Info) is MutexOwner mutexOwner)
                    {
                        w.Mutex = true;
                        FindMutexOwner(w, mutexOwner, Math.Min(readTsc, _allReadTo));
                    }
                    else if (w.Overdue)
                        FindWaker(w);
                }
            _lockWaits = lockWaits;
            foreach (var w in _waiters.Values)
                if (w.Visited == 0)
                    Follow(w);
        }

        // The lock's owner now. Held once a later page finds the same wait going on and the same owner.
        void FindOwner(Waiter w, ulong allReadTo, Dictionary<int, LockWait> lockWaits)
        {
            if (!_lockOwners.Owner.TryGetValue(w.Wait.Object, out uint owner) || owner == 0)
                return;
            if (w.Wait.Start != 0)
            {
                var seen = new LockWait(w.Wait.Start, w.Wait.Object, owner, _lockOwners.From, _lockOwners.To, 0);
                if (_lockWaits.TryGetValue(w.Slot, out var before) && before.Start == seen.Start && before.Lock == seen.Lock && before.Owner == owner)
                    seen = before.To != 0 && allReadTo > before.To + (ulong)(HeldMargin * _tscPerSecond)
                        ? new LockWait(seen.Start, seen.Lock, owner, seen.From, seen.To, before.From)
                        : before; // the page is not there yet (the viewer is behind, or the program ended)
                lockWaits[w.Slot] = seen;
                w.Held = seen.Held;
            }
            _slotOfThread.TryGetValue(owner, out int ownerSlot);
            bool known = _slotOfThread.ContainsKey(owner);
            // Itself: it got the lock after its events were read. Proven, it waits for a lock it holds (an SRW lock taken twice).
            if (known && ownerSlot == w.Slot && w.Held == 0)
                return;
            w.Owner = owner;
            w.Next = known ? ownerSlot : -1;
        }

        // The owner of the mutex it waits for, from the events (MutexOwners). Held (proven) once all rings are read up to a moment
        // after it got the mutex: no release of it before that moment, and the waiter's wait goes on, so at that moment the
        // owner held it while this thread waited for it (as for a lock whose owner was read in the program, FindOwner).
        void FindMutexOwner(Waiter w, MutexOwner owner, ulong allReadTo)
        {
            if (owner.Slot == w.Slot)
                return; // its own: it would have got it (a mutex is taken again by its owner)
            _threadOfGeneration.TryGetValue((owner.Slot, owner.Generation), out uint id);
            bool known = id != 0 && _slotOfThread.TryGetValue(id, out int slot) && slot == owner.Slot;
            w.Owner = id;
            w.Next = known ? owner.Slot : -1;
            if (known && allReadTo != 0 && owner.Since < allReadTo)
                w.Held = allReadTo;
        }

        // The thread that usually ends this wait, if only one can be meant.
        void FindWaker(Waiter w)
        {
            if (w.WakerKnown)
                return;
            w.WakerKnown = true;
            w.Waker = WakerOf(w.Wait.Node);
            // Its own kind (a pool's workers wake each other): not which of them, and no proof of a deadlock (an idle pool was
            // red). Several kinds: the others can end it too.
            if (w.Waker == null || w.Waker.Kind == w.Kind || !w.Waker.Mostly)
                return;
            _slotsOfKind ??= _waitKinds.GroupBy(s => s.Value).ToDictionary(g => g.Key, g => g.Select(s => s.Key).ToList());
            w.Candidates = _slotsOfKind.TryGetValue(w.Waker.Kind, out var slots) ? slots : new List<int>();
            if (w.Candidates.Count == 1)
                w.Next = w.Candidates[0];
        }

        sealed class UsualWaker
        {
            public string Kind = "";
            public bool Mostly; // not also threads of another kind now and then
        }
        const double MostWakes = 0.9;

        // The thread kind that usually ends this wait (from the signals seen, all places that signal together), null: none, or
        // the wait mostly ends without a thread's signal (I/O completions, timeouts). A completion port also gets posts from
        // the threads it serves, but mostly waits for the network: it does not wait for those threads. Waits that did not block
        // (signalled before they began) count neither for nor against: the wait asked about is one that blocks.
        UsualWaker? WakerOf(TreeNode wait)
        {
            if (_usualWakers == null)
            {
                _usualWakers = new Dictionary<int, UsualWaker>();
                var byWait = new Dictionary<int, Dictionary<string, long>>();
                foreach (var link in _treeLinks)
                    if (_treeNodes.TryGetValue(link.Key.From, out var from))
                    {
                        if (!byWait.TryGetValue(link.Key.To, out var kinds))
                            byWait[link.Key.To] = kinds = new Dictionary<string, long>();
                        kinds[from.Kind] = (kinds.TryGetValue(from.Kind, out long n) ? n : 0) + link.Value.Count;
                    }
                foreach (var (node, kinds) in byWait.Select(w => (w.Key, w.Value)))
                {
                    long all = kinds.Values.Sum();
                    if (!_treeNodes.TryGetValue(node, out var to) || to.Woken * 2 < to.WaitsDecided)
                        continue;
                    var most = kinds.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.Ordinal).First();
                    _usualWakers[node] = new UsualWaker { Kind = most.Key, Mostly = most.Value >= MostWakes * all };
                }
            }
            return _usualWakers.TryGetValue(wait.Id, out var waker) ? waker : null;
        }

        Waiter? NextOf(Waiter w) => w.Next >= 0 && _waiters.TryGetValue(w.Next, out var next) ? next : null;

        // Whether its step counts: far longer than usual, or proven (then however short).
        static bool Counts(Waiter w) => w.Overdue || w.Held != 0;

        // The step from a thread to the next is proven: it waits for a lock whose owner was in its own wait at that time.
        static bool Proven(Waiter w, Waiter next) => w.Held != 0 && next.Wait.Start != 0 && w.Held >= next.Wait.Start;

        // From a thread on to whom it waits for, and so on, each thread once for all: a circle, or the end.
        void Follow(Waiter start)
        {
            var way = new List<Waiter>();
            Waiter? w = start;
            while (w != null && w.Visited == 0 && Counts(w))
            {
                w.Visited = 1;
                w.Place = way.Count;
                way.Add(w);
                w = NextOf(w);
            }
            int outside = way.Count; // the threads before the circle (all, without one)
            if (w != null && w.Visited == 1)
            {
                var circle = way.GetRange(w.Place, way.Count - w.Place);
                bool sure = circle.All(x => Proven(x, NextOf(x)!));
                if (sure || circle.All(x => x.Overdue))
                {
                    outside = w.Place;
                    foreach (var x in circle)
                    {
                        x.Stuck = x.InCycle = true;
                        x.Sure = sure;
                        x.Reach = circle.Count;
                    }
                }
            }
            for (int i = outside - 1; i >= 0; i--)
            {
                var x = way[i];
                var next = NextOf(x);
                x.Reach = 1 + (next != null && next != x ? next.Reach : x.Next >= 0 ? 1 : 0);
                if (next != null && (next.InCycle || next.Blocked))
                {
                    x.Stuck = x.Blocked = true;
                    x.Sure = next.Sure && Proven(x, next);
                }
                else
                    // Far longer than usual, and it waits for the answer to its own request (a job it pushed, a request it
                    // sent), or for a thread that is stuck itself. An idle worker whose producer waits for input that does not
                    // come is not stuck; nor is a thread whose lock is held by one that computes.
                    x.Stuck = x.Overdue && (next is { Stuck: true } || _slots.TryGetValue(x.Slot, out var state) && state.WaitIsAnswer);
            }
            foreach (var x in way)
                x.Visited = 2;
            if (start.Visited == 0)
                start.Visited = 2; // a wait as usual
        }

        // What the threads of a kind are sorted by, the one shown first: a deadlock, blocked by one, stuck.
        int Urgency(int slot) => !_waiters.TryGetValue(slot, out var w) || !w.Stuck ? 0 : (w.InCycle ? 4 : w.Blocked ? 2 : 1) + (w.InCycle && w.Sure ? 1 : 0);

        const int MaxChain = 8; // steps shown; the diagnosis (Follow) has no limit

        // Whom a stuck thread waits for: the lock's owner, or the thread that usually ends its wait, what that thread does now,
        // and on while it waits too; it ends at a thread that runs, at an endpoint (no data from the server), where it is not known
        // which thread is meant, or back at a thread of the chain (a deadlock).
        IReadOnlyList<WaitChainStep> WaitChain(Waiter start, ulong now, Func<ulong, FunctionInfo> function)
        {
            var steps = new List<WaitChainStep>();
            var seen = new HashSet<int> { start.Slot };
            for (var w = start; ;)
            {
                string holds = "";
                if (w.Info.Os == OsKind.Lock || w.Mutex)
                {
                    string what = w.Mutex ? "mutex" : "lock";
                    if (w.Next < 0)
                    {
                        steps.Add(new WaitChainStep
                        {
                            Text = w.Owner == 0 ? w.Mutex ? "the mutex's owner is not known (its thread not seen)"
                                    : "the lock's owner is not known (a lock shared by readers, or not seen taken)"
                                : $"the {what} is held by T {w.Owner}, which has ended or made no recorded call",
                        });
                        return steps;
                    }
                    holds = $"(T {w.Owner}) holds the {what}, ";
                }
                else
                {
                    FindWaker(w);
                    if (w.Next < 0)
                    {
                        steps.Add(WithoutNext(w, function));
                        return steps;
                    }
                }
                string kind = _waitKinds.TryGetValue(w.Next, out var k) ? k : "?";
                _waiters.TryGetValue(w.Next, out var next);
                if (!seen.Add(w.Next))
                {
                    string what = w.InCycle ? w.Sure ? "deadlock" : "probably a deadlock" : "";
                    steps.Add(new WaitChainStep
                    {
                        Thread = kind, Node = next?.Wait.Node.Id ?? 0, Waits = true,
                        Text = holds.Replace("lock,", "lock").Replace("mutex,", "mutex") + (w.Next == start.Slot ? "(back to the start)" : "(again)") + (what.Length > 0 ? ": " + what : "") +
                            (what.Length > 0 && !start.InCycle ? " this thread is not in" : ""),
                    });
                    return steps;
                }
                if (steps.Count == MaxChain)
                {
                    int more = start.Reach - 1 - steps.Count;
                    steps.Add(new WaitChainStep
                    {
                        Text = (more > 0 ? $"… and {more} more threads" : "… and so on") +
                            (start.InCycle ? $", then back to the start: {(start.Sure ? "deadlock" : "probably a deadlock")}" : start.Blocked ? ", with a deadlock among them" : ""),
                    });
                    return steps;
                }
                if (next == null)
                {
                    var top = CurrentStack(w.Next).LastOrDefault();
                    steps.Add(new WaitChainStep
                    {
                        Thread = kind,
                        Node = top?.Node.Id ?? 0,
                        Text = holds + (top != null ? $"runs in {function(top.Node.Function).Display}" : "runs"),
                    });
                    return steps;
                }
                double usual = UsualWait(next.Wait);
                steps.Add(new WaitChainStep
                {
                    Thread = kind,
                    Node = next.Wait.Node.Id,
                    Waits = true,
                    Text = holds + $"waits in {next.Info.Display}" +
                        (next.Wait.Start != 0 && now > next.Wait.Start ? $" since {Duration(Ms(now - next.Wait.Start))}" : "") +
                        (double.IsNaN(usual) ? "" : $" (usually {Duration(usual)})"),
                });
                w = next;
            }
        }

        // Where the chain ends without one thread that is waited for.
        WaitChainStep WithoutNext(Waiter w, Func<ulong, FunctionInfo> function)
        {
            if (w.Waker == null)
            {
                var wait = w.Wait;
                string? endpoint = wait.Object != 0 ? wait.Start != 0 ? EndpointAt(wait.Object, wait.Start) : EndpointOf(wait.Object) : null;
                var waited = wait.Object != 0 ? HandleOfAt(wait.Object, wait.Start != 0 ? wait.Start : ulong.MaxValue) : null;
                return new WaitChainStep
                {
                    Text = waited?.Kind == HandleKind.Timer && !waited.Closed ? $"waits for its {waited.Name}"
                        : OsKinds.IsInput(w.Info.Os) && endpoint != null ? $"no data from {endpoint}"
                        : OsKinds.IsInput(w.Info.Os) ? "waits for I/O"
                        : _treeLinks.Keys.Any(l => l.To == wait.Node.Id) ? "mostly ends without another thread (I/O, timeout)"
                        : "no thread has ended this wait before",
                };
            }
            if (w.Waker.Kind == w.Kind)
                return new WaitChainStep { Thread = w.Waker.Kind, Text = "usually woken by another thread of its own kind" };
            if (w.Candidates == null)
                return new WaitChainStep { Thread = w.Waker.Kind, Text = "usually ends this wait, but threads of other kinds do too" };
            if (w.Candidates.Count == 0)
                return new WaitChainStep { Thread = w.Waker.Kind, Text = "not seen running" };
            int waiting = w.Candidates.Count(_waiters.ContainsKey);
            return new WaitChainStep
            {
                Thread = w.Waker.Kind,
                Text = $"one of its {w.Candidates.Count} threads usually ends this wait, which one is not known ({waiting} wait now, {w.Candidates.Count - waiting} run)",
            };
        }
    }
}
