// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    // Which thread ended a wait: the last signal of another thread on what it waited on, made during the wait.
    //
    // The threads' events are read ring by ring, so a wait's end can be there before the signal that ended it. A wait is
    // decided once all threads' events up to its end are there (completeTo of Process), then for good: the result does not
    // depend on how the events were divided into reads, or on which ring is read first. The one that woke a wait is always
    // there then: the runtime publishes a signal's event before it makes the call. Two exceptions, so that one thread does not
    // hold up all others for good: a ring that can't be read for over a second is left out, and with too many undecided ones
    // all are decided. What comes after that for the time decided is counted (WakesTooLate).
    //
    // The signals and the ends of waits are gone through in their order (DecideWakes). Of an object's signals only those a
    // later wait can still need are kept, however many there are: the last one of two threads (the waiting thread's own does
    // not count), and those not known yet to have happened.
    internal sealed partial class StoryBuilder
    {
        enum Outcome : byte
        {
            Open,     // its call has not returned (as far as read)
            Happened,
            Failed,   // it did not signal: a mutex released by a thread not its owner, a post to a window that is not there
        }

        // Something in the order of DecideWakes: a signal, the end of a wait, a thread's first read of a wake-up socket.
        abstract class WakeEvent
        {
            public ulong Tsc;
            public int Slot;
            public uint Generation; // with the slot: the thread
            public bool SameThread(WakeEvent other) => Slot == other.Slot && Generation == other.Generation;
        }

        sealed class SignalCall : WakeEvent
        {
            public Channel On;
            public TreeNode? Node;   // null: its place is not known (the tree is full, its thread's kind not known)
            public Outcome Outcome;
            public int Depth;
            public int ExitsToSkip;  // exits at its depth before the one with its outcome
            public bool Assumed;     // Happened, though its return is not read yet
            public bool TooLate;     // counted in WakesTooLate
            public bool Unexplained; // released a mutex not known as its thread's (another handle of one): if it did not fail,
                                     // what its thread holds is not known (MutexOwners)
        }

        sealed class EndedWait : WakeEvent
        {
            public TreeNode Node = null!;
            public ulong From;         // signals from here on count
            public bool StartKnown, Blocked;
            public Channel On, On2;    // what it waited on
            public Channel[]? Others;  // ... and the others, when all of several ended it
            public IEnumerable<Channel> Channels()
            {
                yield return On;
                if (On2.Kind != StoryBuilder.On.Nothing)
                    yield return On2;
                foreach (var other in Others ?? Array.Empty<Channel>())
                    yield return other;
            }
        }

        sealed class FirstRead : WakeEvent
        {
            public ulong Socket;
        }

        // A wait in which APCs ran: ended by those who queued them, however many (one completion).
        sealed class ApcWait
        {
            public TreeNode Node = null!;
            public int Slot;
            public uint Generation;
            public bool Counted;
        }

        enum On : byte
        {
            Nothing,
            Object,       // an event, a semaphore, a condition variable, a port, a socket with a pair in this process
            PostTo,       // messages to a thread (its id)
            PostUnknown,  // ... to a receiver not known
            ReadsOf,      // the wake-up sockets a thread reads: ends its waits on a completion port (wepoll's epoll)
        }
        readonly struct Channel : IEquatable<Channel>
        {
            public Channel(On kind, ulong key) { Kind = kind; Key = key; }
            public readonly On Kind;
            public readonly ulong Key;
            public bool Equals(Channel other) => Kind == other.Kind && Key == other.Key;
            public override bool Equals(object? other) => other is Channel c && Equals(c);
            public override int GetHashCode() => (Key * 8 + (ulong)Kind).GetHashCode();
            public static Channel ReadsOf(int slot, uint generation) => new Channel(On.ReadsOf, (ulong)slot << 32 | generation);
        }

        // Below this a wait did not block: the object was signalled already, the data there. Who signalled it before is not
        // looked for, and it does not count as one that ended without a thread. Measured (two threads answering each other,
        // 600,000 waits): signalled before they began 0.5 us, 99 % under 4 us; ended by a signal 4.8 us, 1 % under 3.5.
        const double NotBlockedMs = 0.004;
        // A signal call that fails does so at once. One that has not returned after this time has signalled (its thread waits
        // in the same call: SignalObjectAndWait, a send with its buffer full).
        const double FailsWithin = 1.0; // seconds
        // Waits are kept until their signals can be there. A reader that does not get there (it is far behind for good): the
        // oldest are decided with what is there.
        const int MaxWakeEvents = 2_000_000;

        readonly List<WakeEvent> _wakeEvents = new List<WakeEvent>();             // not gone through yet
        readonly List<(EndedWait Wait, List<SignalCall> Signals)> _undecidedWaits =     // gone through, its signal still open:
            new List<(EndedWait, List<SignalCall>)>();                            // those it can be, the latest first
        readonly Dictionary<Channel, List<SignalCall>> _signals = new Dictionary<Channel, List<SignalCall>>(); // in their order
        readonly Dictionary<ulong, List<Channel>> _readersOf = new Dictionary<ulong, List<Channel>>(); // socket -> the threads that read it
        readonly Dictionary<int, HashSet<ulong>> _slotReads = new Dictionary<int, HashSet<ulong>>();   // the sockets noted for its thread
        readonly Dictionary<int, SignalCall> _openSignals = new Dictionary<int, SignalCall>();         // per slot: its signal not returned yet
        readonly List<(ApcWait Wait, SignalCall Queued)> _apcWakes = new List<(ApcWait, SignalCall)>();
        // APCs queued (QueueUserAPC) by their token, not run yet as far as read; and APCs seen run whose queuing was not read
        // yet (the queuer's ring read after the target's).
        readonly Dictionary<ulong, SignalCall> _apcsQueued = new Dictionary<ulong, SignalCall>();
        readonly Dictionary<ulong, ApcWait> _apcsRunEarly = new Dictionary<ulong, ApcWait>();
        // Work given to the Windows thread pool (SubmitThreadpoolWork, TrySubmitThreadpoolCallback, QueueUserWorkItem) by its
        // token, its callback not seen run yet; callbacks seen run whose submit was not read yet; and the links to make.
        readonly Dictionary<ulong, SignalCall> _poolSubmits = new Dictionary<ulong, SignalCall>();
        readonly Dictionary<ulong, PoolRun> _poolRunsEarly = new Dictionary<ulong, PoolRun>();
        readonly List<(PoolRun Run, SignalCall Submit)> _poolLinks = new List<(PoolRun, SignalCall)>();
        sealed class PoolRun
        {
            public TreeNode Node = null!; // the callback's node
            public int Slot;
            public uint Generation;
            public ulong Tsc;
        }
        readonly Dictionary<(int Slot, uint Generation), ulong> _heldWakes = new Dictionary<(int, uint), ulong>(); // events held for their thread's kind: from when on
        readonly Dictionary<(int Slot, uint Generation), uint> _threadOfGeneration = new Dictionary<(int, uint), uint>(); // its thread id
        ulong _newestEvent, _decidedTo;
        ulong _allReadTo;              // all events before it are there, without exception (0: not known)
        ulong _unsureFrom, _unsureTo;  // the time decided without all of its events, as long as they may still come
        /// <summary>Signals and ends of waits that came after their time was decided without them, and signals that failed, as
        /// came out after they were taken for ones that happened: so many wakes may be missing, or another thread's.</summary>
        public long WakesTooLate { get; private set; }
        int _signalsKept; // after the last clean-up

        /// <summary>Objects (and receivers of messages) whose signals are kept now.</summary>
        internal int SignalledObjects => _signals.Count;
        internal int SignalsKept => _signals.Values.Sum(s => s.Count);

        // ---- Noted while the events are gone through, thread by thread

        // Before the tree takes the event. Returns the signal that starts here: the tree gives it its place.
        SignalCall? NoteSignal(int slot, uint generation, RawEvent e, FunctionInfo info)
        {
            if (e.IsExit)
            {
                // Its outcome: the exit at its own depth (an APC run in an alertable SignalObjectAndWait, deeper, is not).
                if (_openSignals.Count > 0 && _openSignals.TryGetValue(slot, out var open) && e.Depth <= open.Depth)
                {
                    if (open.ExitsToSkip > 0 && !e.Failed)
                        open.ExitsToSkip--;
                    else
                        Returned(slot, open, e.Failed && e.Tsc - Math.Min(e.Tsc, open.Tsc) <= FailsWithin * _tscPerSecond);
                }
                return null;
            }
            if (info.Os == OsKind.None)
                return null;
            if (info.Os == OsKind.Read && e.Object != 0 && _socketPairs.ContainsKey(e.Object))
            {
                if (!_slotReads.TryGetValue(slot, out var reads))
                    _slotReads[slot] = reads = new HashSet<ulong>();
                if (reads.Add(e.Object))
                    _wakeEvents.Add(new FirstRead { Tsc = e.Tsc, Slot = slot, Generation = generation, Socket = e.Object });
                return null;
            }
            ulong paired = PairedWrite(info, e.Object);
            if (info.Os != OsKind.Signal && paired == 0)
                return null;
            string api = info.Method;
            var signal = new SignalCall { Tsc = e.Tsc, Slot = slot, Generation = generation, Depth = e.Depth };
            if (api == "QueueUserAPC")
            {
                // Its object is the APC's token (0: none): the wait the APC runs in takes it (TakeApc), not the end of a wait
                // on an object.
                signal.Outcome = Outcome.Happened;
                if (e.Object != 0)
                    if (_apcsRunEarly.TryGetValue(e.Object, out var ran))
                    {
                        _apcsRunEarly.Remove(e.Object);
                        _apcWakes.Add((ran, signal));
                    }
                    else
                        _apcsQueued[e.Object] = signal;
                return signal;
            }
            // A mutex released (its signal is noted below as any other), also a pool callback's when it returns (a little later);
            // SignalObjectAndWait's signal on one, and on a handle not known (an event, or another handle of a mutex).
            if (api == "ReleaseMutex" || api == "ReleaseMutexWhenCallbackReturns")
                signal.Unexplained = MutexReleased(slot, generation, e.Object, e.Tsc);
            // (At once: its outcome is its wait's, which may never end.)
            else if (api.StartsWith("SignalObjectAndWait", StringComparison.Ordinal) &&
                (MutexAt(e.Object, e.Tsc) != null ? MutexReleased(slot, generation, e.Object, e.Tsc)
                    : HandleOfAt(e.Object, e.Tsc) is not OsHandle known || known.Kind == HandleKind.Unknown))
                ForgetMutexesOf(slot);
            if (OsKinds.IsPoolSubmit(api))
            {
                // Its object is the submit's token (0: not wrapped): the callback's run with it links them (TakePoolRun), as
                // for an APC; it ends no wait.
                signal.Outcome = Outcome.Happened;
                if (e.Object != 0)
                    if (_poolRunsEarly.TryGetValue(e.Object, out var ran))
                    {
                        _poolRunsEarly.Remove(e.Object);
                        _poolLinks.Add((ran, signal));
                    }
                    else
                        _poolSubmits[e.Object] = signal;
                return signal;
            }
            if (_openSignals.TryGetValue(slot, out var before))
                Returned(slot, before, false); // its exit was not seen
            if (api.StartsWith("PostThreadMessage", StringComparison.Ordinal) || api.StartsWith("PostMessage", StringComparison.Ordinal))
            {
                // To whom: the thread (PostThreadMessage's first argument) or the window's thread (PostMessage's); 0: not known.
                // All posts went to one list, and a GUI thread's wait took the last post to another GUI thread as its waker.
                uint to = api.StartsWith("PostThreadMessage", StringComparison.Ordinal) ? (uint)e.Object : WindowThread(e.Object);
                signal.On = to != 0 ? new Channel(On.PostTo, to) : new Channel(On.PostUnknown, 0);
            }
            else
            {
                signal.On = new Channel(On.Object, paired != 0 ? paired : e.Object);
                // SignalObjectAndWait's signal part: a call of its own, over before the wait; whether it signalled the exit of
                // the wait after it says (WAIT_FAILED).
                signal.ExitsToSkip = api.StartsWith("SignalObjectAndWait", StringComparison.Ordinal) ? 1 : 0;
            }
            _openSignals[slot] = signal;
            _wakeEvents.Add(signal);
            return signal;
        }

        void Returned(int slot, SignalCall signal, bool failed)
        {
            _openSignals.Remove(slot);
            if (signal.Unexplained && !failed)
                ForgetMutexesOf(slot);
            if (signal.Outcome == Outcome.Open)
                signal.Outcome = failed ? Outcome.Failed : Outcome.Happened;
            else if (failed && signal.Assumed)
            {
                // It failed at once, only its return was read late (its ring could not be read): a wait decided meanwhile may
                // have it as its waker. Later ones don't.
                signal.Outcome = Outcome.Failed;
                CountTooLate(signal);
            }
            signal.Assumed = false;
        }

        void CountTooLate(SignalCall signal)
        {
            if (!signal.TooLate)
                WakesTooLate++;
            signal.TooLate = true;
        }

        // The slot's signal will not be seen returning (events lost, another thread's events from here): it counts.
        void SignalNotSeenReturning(int slot)
        {
            if (_openSignals.TryGetValue(slot, out var open))
                Returned(slot, open, false);
        }

        // Another thread has the slot: what it reads is its own.
        void ForgetReads(int slot) => _slotReads.Remove(slot);

        // A wait has ended (not one that APCs ended, see TakeApc). blockedMs: how long, without what ran inside it.
        void NoteWaitEnd(int slot, uint generation, TreeFrame frame, RawEvent e, FunctionInfo info, double blockedMs)
        {
            if (_makingAgain)
                return;
            // A mutex it got (one of several: the one that ended it; all of them: each): its owner now (MutexOwners).
            if (e.WaitEnd is WaitEnd.Signalled or WaitEnd.Abandoned)
                MutexTaken(slot, generation, e.Object != 0 ? e.Object : frame.Object, e.Tsc);
            else if (e.WaitEnd is WaitEnd.All or WaitEnd.AllAbandoned) // all of them its, also with one abandoned
            {
                MutexTaken(slot, generation, frame.Object, e.Tsc);
                if (frame.AlsoOn != null)
                    foreach (ulong other in frame.AlsoOn)
                        MutexTaken(slot, generation, other, e.Tsc);
            }
            bool known = frame.Start != 0;
            var wait = new EndedWait
            {
                Tsc = e.Tsc, Slot = slot, Generation = generation, Node = frame.Node,
                From = known ? frame.Start : e.Tsc - Math.Min(e.Tsc, (ulong)_tscPerSecond),
                StartKnown = known, Blocked = blockedMs >= NotBlockedMs,
            };
            // How it ended says whose signal it can be (an older runtime does not say it: any on its first object). A
            // wait that timed out, failed, got an abandoned mutex, or in which completion routines ran: nobody's. Decided in
            // its turn, as the others.
            if (e.WaitEnd is WaitEnd.TimedOut or WaitEnd.Failed or WaitEnd.Abandoned or WaitEnd.AllAbandoned or WaitEnd.Apc)
            {
                _wakeEvents.Add(wait);
                return;
            }
            if (info.Os == OsKind.Message && e.WaitEnd != WaitEnd.Signalled)
            {
                // Only posts to this thread (its id as read with its events), or to a receiver not known. A thread whose id is not
                // known (it came and went between two reads): only the latter; it took every post for its own.
                wait.On = new Channel(On.PostUnknown, 0);
                if (_threadOfGeneration.TryGetValue((slot, generation), out uint me))
                    wait.On2 = new Channel(On.PostTo, me);
            }
            else if ((e.WaitEnd == WaitEnd.Signalled ? e.Object : frame.Object) is ulong on && on != 0 && info.Os != OsKind.Lock)
            {
                wait.On = new Channel(On.Object, on); // of several objects: the one that ended it, where known
                // A wait on a port is also ended by a write to a pair the thread reads.
                if (info.Os == OsKind.Poll && _slotReads.ContainsKey(slot) && !_socketPairs.ContainsKey(on))
                    wait.On2 = Channel.ReadsOf(slot, generation);
            }
            if (e.WaitEnd == WaitEnd.All) // a message loop's: its first object too, the channels above are the messages
                wait.Others = (info.Os == OsKind.Message && frame.Object != 0 ? new[] { frame.Object } : Array.Empty<ulong>())
                    .Concat(frame.AlsoOn ?? Enumerable.Empty<ulong>()).Select(o => new Channel(On.Object, o)).ToArray();
            if (wait.On.Kind == On.Nothing)
                Decided(wait, null); // no thread signals it
            else
                _wakeEvents.Add(wait);
        }

        // An APC starts to run in a wait (the runtime's "QueueUserAPC (runs)" with its QueueUserAPC's token): the queuer
        // with that token woke this wait. Exact, whatever ran in the wait besides (completion routines, a window procedure
        // of a sent message): the order of APCs and of their reading did not need guessing. Its queuer
        // read later: linked then (NoteSignal). Queued by the thread itself: no link, still an APC run (no signal ended it).
        void TakeApc(int slot, uint generation, TreeFrame wait, ulong token, Func<ulong, FunctionInfo> function)
        {
            if (_makingAgain)
                return;
            if (!OsKinds.IsWait(function(wait.Node.Function).Os))
                return;
            var apcs = wait.Apcs ??= new ApcWait { Node = wait.Node, Slot = slot, Generation = generation };
            if (token == 0)
                return;
            if (_apcsQueued.TryGetValue(token, out var queued))
            {
                _apcsQueued.Remove(token);
                _apcWakes.Add((apcs, queued));
            }
            else
                _apcsRunEarly[token] = apcs;
        }

        // A thread pool callback started (the runtime's "thread pool callback (runs)" with its submit's token, right before it):
        // its submitter is linked to its node. Submitted by the thread itself: no link.
        void TakePoolRun(int slot, uint generation, TreeNode node, ulong token, ulong tsc)
        {
            if (_makingAgain)
                return;
            var run = new PoolRun { Node = node, Slot = slot, Generation = generation, Tsc = tsc };
            if (_poolSubmits.TryGetValue(token, out var submit))
            {
                _poolSubmits.Remove(token);
                _poolLinks.Add((run, submit));
            }
            else
                _poolRunsEarly[token] = run;
        }

        // Events held for their thread's kind (Process): what they signal and wait for is not noted yet, the others' waits
        // can't be decided without them.
        void HoldWakes(int slot, uint generation, RawEvent e, FunctionInfo info)
        {
            if ((info.Os == OsKind.Signal || info.Os == OsKind.Write || OsKinds.IsWait(info.Os)) && !_heldWakes.ContainsKey((slot, generation)))
                _heldWakes[(slot, generation)] = e.Tsc;
        }

        // ---- Decided

        // After a batch. completeTo: all events before it are there (0: not known, the waits are decided with what is there;
        // MaxValue: there are no more events). allReadTo: without leaving out a ring that can't be read (0: as completeTo).
        void DecideWakes(ulong completeTo, ulong allReadTo)
        {
            foreach (var (wait, queued) in _apcWakes)
                if (queued.Slot != wait.Slot || queued.Generation != wait.Generation)
                {
                    if (!wait.Counted && queued.Node != null)
                    {
                        wait.Counted = true;
                        wait.Node.Woken++;
                    }
                    Link(wait.Node, wait.Slot, wait.Generation, queued);
                }
            _apcWakes.Clear();
            foreach (var (run, submit) in _poolLinks)
                if (submit.Slot != run.Slot || submit.Generation != run.Generation)
                    Link(run.Node, run.Slot, run.Generation, submit);
            _poolLinks.Clear();

            ulong to = completeTo == 0 ? _newestEvent + 1 : completeTo, all = allReadTo == 0 ? to : allReadTo;
            if (completeTo != ulong.MaxValue)
                foreach (ulong held in _heldWakes.Values)
                    (to, all) = (Math.Min(to, held), Math.Min(all, held));
            _allReadTo = completeTo == 0 ? 0 : all;
            if (_wakeEvents.Count > MaxWakeEvents)
            {
                Perf.Count("story: wakes decided early (the reader is far behind)", _wakeEvents.Count);
                to = Math.Max(to, _newestEvent + 1);
            }
            _decidedTo = Math.Max(_decidedTo, to);

            // The calls that have not returned by then: those that started long enough before have signalled.
            ulong seen = Math.Min(_decidedTo, _newestEvent), failsWithin = (ulong)(FailsWithin * _tscPerSecond);
            foreach (var open in _openSignals.Values)
                if (open.Outcome == Outcome.Open && (completeTo == ulong.MaxValue || seen > open.Tsc + failsWithin))
                    (open.Outcome, open.Assumed) = (Outcome.Happened, true);

            for (int i = 0, kept = 0; i <= _undecidedWaits.Count; i++)
            {
                if (i == _undecidedWaits.Count)
                {
                    _undecidedWaits.RemoveRange(kept, i - kept);
                    break;
                }
                var (wait, signals) = _undecidedWaits[i];
                signals.RemoveAll(s => s.Outcome == Outcome.Failed);
                if (signals.Count > 0 && signals[0].Outcome == Outcome.Open)
                    _undecidedWaits[kept++] = (wait, signals);
                else
                    Decided(wait, signals.FirstOrDefault());
            }

            // Those before it, in their order: at the same time a signal before the end of a wait, the higher slot's as the
            // later one.
            int later = 0, n = 0;
            var order = new (ulong Tsc, int Rank, int Place)[_wakeEvents.Count];
            var due = new WakeEvent[_wakeEvents.Count];
            for (int i = 0; i < _wakeEvents.Count; i++)
                if (_wakeEvents[i] is var e && e.Tsc < _decidedTo)
                {
                    if (e.Tsc >= _unsureFrom && e.Tsc < _unsureTo)
                        if (e is SignalCall { Outcome: not Outcome.Failed } signal)
                            CountTooLate(signal);
                        else if (e is EndedWait { On: { Kind: not On.Nothing } })
                            WakesTooLate++;
                    order[n] = (e.Tsc, e is EndedWait ? int.MaxValue : e is FirstRead ? -1 : e.Slot, n);
                    due[n++] = e;
                }
                else
                    _wakeEvents[later++] = e;
            _wakeEvents.RemoveRange(later, _wakeEvents.Count - later);
            // (After the events of this batch: those that came too late are among them.)
            (_unsureFrom, _unsureTo) = all >= _decidedTo ? (0, 0) : (_unsureTo == 0 ? all : Math.Min(_unsureFrom, all), _decidedTo);
            Array.Sort(order, due, 0, n, ByTime.Instance);
            for (int i = 0; i < n; i++)
                switch (due[i])
                {
                    case SignalCall signal:
                        Signalled(signal);
                        break;
                    case EndedWait wait:
                        WaitEnded(wait);
                        break;
                    case FirstRead read:
                        if (!_readersOf.TryGetValue(read.Socket, out var readers))
                            _readersOf[read.Socket] = readers = new List<Channel>();
                        readers.Add(Channel.ReadsOf(read.Slot, read.Generation));
                        break;
                }
            if (_signals.Count > 2 * _signalsKept + 1024)
                ForgetSignals();
        }

        sealed class ByTime : IComparer<(ulong Tsc, int Rank, int Place)>
        {
            public static readonly ByTime Instance = new ByTime();
            public int Compare((ulong Tsc, int Rank, int Place) a, (ulong Tsc, int Rank, int Place) b) =>
                a.Tsc != b.Tsc ? a.Tsc.CompareTo(b.Tsc) : a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : a.Place.CompareTo(b.Place);
        }

        // Later by time, then by slot (an order of its own for signals at the same time).
        static bool Later(ulong tsc, int slot, ulong thanTsc, int thanSlot) => tsc > thanTsc || tsc == thanTsc && slot > thanSlot;

        void Signalled(SignalCall signal)
        {
            if (signal.Outcome == Outcome.Failed)
                return;
            Keep(signal.On, signal);
            if (signal.On.Kind == On.Object && _readersOf.TryGetValue(signal.On.Key, out var readers))
                foreach (var reader in readers)
                    Keep(reader, signal);
        }

        void Keep(Channel channel, SignalCall signal)
        {
            if (!_signals.TryGetValue(channel, out var signals))
                _signals[channel] = signals = new List<SignalCall>(2);
            int at = signals.Count;
            while (at > 0 && Later(signals[at - 1].Tsc, signals[at - 1].Slot, signal.Tsc, signal.Slot))
                at--; // read later than it should have been (its wait was decided early)
            signals.Insert(at, signal);
            // The last one of two threads that happened; the open ones all, also taken for ones that happened: they may still
            // turn out to have failed, then one before them counts (at most one per thread: its call that has not returned).
            SignalCall? last = null;
            bool enough = false;
            for (int i = signals.Count - 1; i >= 0; i--)
            {
                var s = signals[i];
                if (s.Outcome == Outcome.Open || s.Assumed)
                    continue;
                if (s.Outcome == Outcome.Failed || enough || last != null && s.SameThread(last))
                    signals.RemoveAt(i);
                else if (last == null)
                    last = s;
                else
                    enough = true;
            }
        }

        void WaitEnded(EndedWait wait)
        {
            SignalCall? signal = null;
            foreach (var channel in wait.Channels())
                if (LastOn(channel, wait) is SignalCall last && (signal == null || Later(last.Tsc, last.Slot, signal.Tsc, signal.Slot)))
                    signal = last;
            if (signal == null || signal.Outcome == Outcome.Happened)
            {
                Decided(wait, signal);
                return;
            }
            // Whether it happened is not known yet: the wait is decided then, with the signals as they are now.
            var signals = new List<SignalCall>();
            foreach (var channel in wait.Channels())
                if (_signals.TryGetValue(channel, out var on))
                    signals.AddRange(on.Where(s => Ends(s, wait)));
            signals.Sort((a, b) => Later(a.Tsc, a.Slot, b.Tsc, b.Slot) ? -1 : 1);
            _undecidedWaits.Add((wait, signals));
        }

        static bool Ends(SignalCall signal, EndedWait wait) =>
            signal.Outcome != Outcome.Failed && signal.Tsc >= wait.From && signal.Tsc <= wait.Tsc && !signal.SameThread(wait);

        SignalCall? LastOn(Channel channel, EndedWait wait)
        {
            if (_signals.TryGetValue(channel, out var signals))
                for (int i = signals.Count - 1; i >= 0 && signals[i].Tsc >= wait.From; i--)
                    if (Ends(signals[i], wait))
                        return signals[i];
            return null;
        }

        // For good. Counted together with its signal: while many waits are not decided yet, the usual waker stays.
        void Decided(EndedWait wait, SignalCall? signal)
        {
            if (signal != null || wait.Blocked && wait.StartKnown)
                wait.Node.WaitsDecided++;
            if (signal?.Node == null)
                return;
            wait.Node.Woken++;
            Link(wait.Node, wait.Slot, wait.Generation, signal);
        }

        void Link(TreeNode wait, int slot, uint generation, SignalCall signal)
        {
            if (signal.Node == null)
                return;
            var key = (signal.Node.Id, wait.Id);
            _treeLinks.TryGetValue(key, out var link);
            _treeLinks[key] = (link.Count + 1, Math.Max(link.Tsc, signal.Tsc));
            // ... and per pair of threads, for kinds split into a box per thread (CallTreeLinks).
            var slotKey = (signal.Node.Id, wait.Id, signal.Slot, slot);
            _slotLinks.TryGetValue(slotKey, out var slotLink);
            _slotLinks[slotKey] = (slotLink.Count + 1, Math.Max(slotLink.Tsc, signal.Tsc));
            // The latest signal's, in whatever order they are decided (an open one later).
            if (wait.WokenBy.Kind == null || Later(signal.Tsc, signal.Slot, wait.WokenBy.Tsc, wait.WokenBy.Slot))
                wait.WokenBy = new OtherThread(signal.Slot, signal.Generation, signal.Tsc, signal.Node.Kind);
            if (signal.Node.Wakes.Kind == null || Later(signal.Tsc, slot, signal.Node.Wakes.Tsc, signal.Node.Wakes.Slot))
                signal.Node.Wakes = new OtherThread(slot, generation, signal.Tsc, wait.Kind);
            Touch(wait.Kind);
            Touch(signal.Node.Kind);
        }

        // The signals no wait can need any more: older than a second (a wait whose start was lost looks that far back), on
        // something no thread is waiting on since before them. Objects come and go (connections): their signals stayed for good.
        void ForgetSignals()
        {
            var waited = new HashSet<Channel>();
            foreach (var e in _wakeEvents)
                if (e is EndedWait wait)
                    waited.UnionWith(wait.Channels());
            bool messages = false;
            foreach (var (slot, ts) in _treeSlots.Select(kv => (kv.Key, kv.Value)))
                foreach (var frame in ts.Stack)
                {
                    if (_lastFunction == null)
                        break;
                    var os = _lastFunction(frame.Node.Function).Os;
                    if (!OsKinds.IsWait(os))
                        continue;
                    messages |= os == OsKind.Message;
                    waited.Add(new Channel(On.Object, frame.Object));
                    foreach (ulong other in frame.AlsoOn ?? Enumerable.Empty<ulong>())
                        waited.Add(new Channel(On.Object, other));
                    _generationOfSlot.TryGetValue(slot, out uint generation); // 0: a runtime without
                    waited.Add(Channel.ReadsOf(slot, generation));
                }
            ulong old = _decidedTo == ulong.MaxValue ? _newestEvent : _decidedTo;
            old -= Math.Min(old, (ulong)_tscPerSecond);
            foreach (var kv in _signals.ToList())
                if (kv.Value[kv.Value.Count - 1].Tsc < old && !waited.Contains(kv.Key) && !(messages && kv.Key.Kind is On.PostTo or On.PostUnknown))
                    _signals.Remove(kv.Key);
            foreach (var kv in _readersOf.ToList())
            {
                kv.Value.RemoveAll(r => _generationOfSlot.TryGetValue((int)(r.Key >> 32), out uint now) && now != (uint)r.Key);
                if (kv.Value.Count == 0)
                    _readersOf.Remove(kv.Key);
            }
            _signalsKept = _signals.Count;
        }

        // After a batch (its APCs' runs taken: a whole batch of more than the cap lost none): the oldest
        // tokens beyond the caps go (their APC never ran, or ran unseen; their queuing never read).
        void TrimApcs()
        {
            static void Trim<T>(Dictionary<ulong, T> tokens, int cap)
            {
                if (tokens.Count > cap)
                    foreach (ulong token in tokens.Keys.OrderBy(t => t).Take(tokens.Count - cap).ToList())
                        tokens.Remove(token);
            }
            Trim(_apcsQueued, 4096);
            Trim(_apcsRunEarly, 1024);
            // A pool's tokens are not in their order (the work object's place comes first): the oldest by time.
            if (_poolSubmits.Count > 16384)
                foreach (ulong token in _poolSubmits.OrderBy(t => t.Value.Tsc).Take(_poolSubmits.Count - 16384).Select(t => t.Key).ToList())
                    _poolSubmits.Remove(token);
            if (_poolRunsEarly.Count > 4096)
                foreach (ulong token in _poolRunsEarly.OrderBy(t => t.Value.Tsc).Take(_poolRunsEarly.Count - 4096).Select(t => t.Key).ToList())
                    _poolRunsEarly.Remove(token);
        }
    }
}
