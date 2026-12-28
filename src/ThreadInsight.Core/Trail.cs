// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    /// <summary>
    /// One trail through a recording, for a replay a person can follow: step by step through one
    /// thread's calls; when the thread begins to wait, on in the thread it woke before (its signal's
    /// hand-over), else in whatever thread does something next (the time nothing happened skipped).
    /// Time never goes back along the trail (a thread woken before the moment is met where it is by then).
    /// </summary>
    public sealed class Trail
    {
        public enum StepKind
        {
            Call,       // the thread calls an own function
            OsCall,     // ... an OS function
            Signal,     // ... a signal that woke Other
            WaitBegin,  // the thread begins to wait
            WaitEnd,    // the thread's wait ends (by Other's signal, or by itself: a sleep, a timeout, I/O)
            WokenUp,    // the trail came here with the signal: the thread Other woke
        }

        public sealed class Step
        {
            public int Number { get; internal set; }             // from 1
            public ulong Tsc { get; internal set; }
            public ThreadTimeline.Lane Lane { get; internal set; } = null!;
            public ulong Function { get; internal set; }
            public StepKind Kind { get; internal set; }
            public ulong End { get; internal set; }              // the call's or wait's end (0: not known)
            public ThreadTimeline.Lane? Other { get; internal set; } // a signal: the thread it woke; a wake-up: the thread that woke it
            public ulong OtherFunction { get; internal set; }    // ... and that thread's signal
            public bool FromOtherThread { get; internal set; }   // the trail came from another thread
            public ulong Before { get; internal set; }           // the moment of the step before (0: the first)
            public ulong WokenAt { get; internal set; }          // WokenUp: when it woke (before Tsc: it went on since)
            public bool GoesToWoken { get; internal set; }       // WaitBegin: the trail goes on in the thread it woke
            // The state after it, for going back.
            internal int LaneAfter;
            internal List<ThreadTimeline.Wake> PendingAfter = new List<ThreadTimeline.Wake>();
        }

        readonly ThreadTimeline _timeline;
        readonly List<Step> _history = new List<Step>();
        List<ThreadTimeline.Wake> _pending = new List<ThreadTimeline.Wake>(); // threads the followed thread woke, not followed yet
        int _lane = -1;
        ulong _at;
        int _number;

        public Trail(ThreadTimeline timeline, ulong at)
        {
            _timeline = timeline;
            _at = at;
        }

        /// <summary>How much it stops at: 0 the main calls, signals and waits, 1 all own calls, 2 all OS calls too.</summary>
        public int Detail { get; set; }

        public Step? Current => _history.Count > 0 ? _history[_history.Count - 1] : null;

        /// <summary>The steps so far, oldest first.</summary>
        public IReadOnlyList<Step> History => _history;

        /// <summary>The thread followed (-1: none yet).</summary>
        public int Lane => _lane;

        /// <summary>
        /// Starts anew at a call of a thread (the function picked on the page): that call is the first
        /// step, whatever the detail chosen.
        /// </summary>
        public Step StartAt(int lane, ulong tsc, ulong end, ulong function)
        {
            Reset(tsc, lane);
            var step = new Step
            {
                Kind = StepKind.Call,
                Lane = _timeline.Lanes[lane],
                Tsc = tsc,
                End = end,
                Function = function,
                Number = ++_number,
                LaneAfter = lane,
            };
            _history.Add(step);
            return step;
        }

        /// <summary>Starts anew at a moment (the slider moved), following a thread (-1: whoever is next).</summary>
        public void Reset(ulong at, int lane = -1)
        {
            _history.Clear();
            _pending = new List<ThreadTimeline.Wake>();
            _lane = lane;
            _at = at;
        }

        /// <summary>Goes on in another thread from the moment shown.</summary>
        public void Follow(int lane)
        {
            _lane = lane;
            _pending = new List<ThreadTimeline.Wake>();
            if (Current != null)
            {
                // A wait the trail stood in is not this thread's.
                Current.LaneAfter = lane;
                Current.PendingAfter = new List<ThreadTimeline.Wake>();
                _left = true;
            }
        }
        bool _left; // the followed thread was changed by hand: the last step's wait is not the thread's

        /// <summary>Also what ran before the program's main function (global objects, the runtime's start); else the trail begins at main.</summary>
        public bool BeforeMain { get; set; }

        /// <summary>The next step at the detail chosen, null at the end of the recording.</summary>
        public Step? Next() => Advance(Detail, _at);

        /// <summary>The next call the thread makes, also inside the call it is at (an own or an OS function, at any depth).</summary>
        public Step? Into() => Advance(2, _at);

        /// <summary>The thread's next call after the call it is at has returned (what that call calls is passed).</summary>
        public Step? Over()
        {
            var cur = Current;
            bool call = cur != null && (cur.Kind == StepKind.Call || cur.Kind == StepKind.OsCall || cur.Kind == StepKind.Signal) && cur.End > _at && !_left;
            return Advance(2, call ? Pass(cur!.End) : _at);
        }

        /// <summary>
        /// Out of the function the thread is in: its next call after that function has returned.
        /// Null: nothing to step out to (it is in its loop, the function called from its entry), or the end.
        /// </summary>
        public Step? Out()
        {
            if (Current != null && Current.Kind == StepKind.WaitBegin && !_left)
                return Advance(2, _at); // it waits: on as a step does
            if (_lane < 0 || Current == null || _left)
                return null;
            return _timeline.EnclosingEnd(_lane, _at) is ulong end ? Advance(2, Pass(end)) : null;
        }

        /// <summary>On to where the thread next has to do with another: its next signal that wakes one, its next wait, or the next thread's step.</summary>
        public Step? ToHandOver()
        {
            int count = _history.Count, number = _number;
            var before = Current;
            Step? step;
            int guard = 0;
            do
                step = Advance(0, _at);
            while (step != null && (step.Kind == StepKind.Call || step.Kind == StepKind.OsCall) && !step.FromOtherThread && ++guard < 1000000);
            // The calls passed on the way are not steps: one step from where it was.
            if (_history.Count > count + 1)
            {
                var last = _history[_history.Count - 1];
                _history.RemoveRange(count, _history.Count - count - 1);
                last.Number = _number = number + 1;
                last.Before = before?.Tsc ?? 0;
            }
            return _history.Count > count ? _history[_history.Count - 1] : null;
        }

        // What the thread does up to a moment is passed without a stop; the threads it wakes
        // meanwhile are still followed when it waits.
        ulong Pass(ulong to)
        {
            if (_lane >= 0)
                foreach (int i in _timeline.Lanes[_lane].Steps)
                {
                    var e = _timeline.Steps[i];
                    if (e.Tsc > to)
                        break;
                    if (e.Tsc > _at && e.Kind == ThreadTimeline.StepKind.Signal && e.Wake >= 0)
                        _pending.Add(_timeline.Wakes[e.Wake]);
                }
            return Math.Max(_at, to);
        }

        Step? Advance(int detail, ulong after)
        {
            if (!BeforeMain && _timeline.MainStart != 0 && after < _timeline.MainStart)
                after = _timeline.MainStart - 1; // from main on
            _at = Math.Max(_at, after);
            var lanes = _timeline.Lanes;
            var cur = Current;
            bool waiting = cur != null && cur.Kind == StepKind.WaitBegin && !_left;
            Step step;
            if (waiting && _pending.Count > 0)
            {
                // The thread waits: on in the thread it woke.
                var wake = _pending[0];
                var woken = lanes[wake.To];
                int w = woken.FirstEndingAfter(wake.ToTsc - Math.Min(wake.ToTsc, 1UL));
                step = new Step
                {
                    Kind = StepKind.WokenUp,
                    Lane = woken,
                    Tsc = Math.Max(_at, wake.ToTsc),
                    WokenAt = wake.ToTsc,
                    Function = w < woken.WaitEnd.Length && woken.WaitEnd[w] == wake.ToTsc ? woken.WaitFunction[w] : 0,
                    Other = lanes[wake.From],
                    OtherFunction = wake.Function,
                    FromOtherThread = true,
                };
                _pending = new List<ThreadTimeline.Wake>();
                _lane = wake.To;
            }
            else
            {
                int i = _lane >= 0 && !waiting ? _timeline.NextStep(_at, detail, _lane) : -1;
                if (i < 0)
                    i = _timeline.NextStep(_at, detail); // it waits, or has ended: whoever does something next
                if (i < 0)
                    return null;
                var e = _timeline.Steps[i];
                step = new Step
                {
                    Kind = e.Kind == ThreadTimeline.StepKind.Call ? StepKind.Call : e.Kind == ThreadTimeline.StepKind.OsCall ? StepKind.OsCall
                        : e.Kind == ThreadTimeline.StepKind.Signal ? StepKind.Signal : e.Kind == ThreadTimeline.StepKind.WaitBegin ? StepKind.WaitBegin : StepKind.WaitEnd,
                    Lane = lanes[e.Lane],
                    Tsc = e.Tsc,
                    End = e.End,
                    Function = e.Function,
                    FromOtherThread = _lane >= 0 && e.Lane != _lane,
                };
                if (e.Lane != _lane)
                    _pending = new List<ThreadTimeline.Wake>();
                _lane = e.Lane;
                if (e.Wake >= 0)
                {
                    var wake = _timeline.Wakes[e.Wake];
                    if (e.Kind == ThreadTimeline.StepKind.Signal)
                    {
                        step.Other = lanes[wake.To];
                        _pending.Add(wake);
                    }
                    else
                    {
                        step.Other = lanes[wake.From];
                        step.OtherFunction = wake.Function;
                    }
                }
                else if (e.Kind == ThreadTimeline.StepKind.Signal)
                    step.Kind = StepKind.OsCall; // a signal nobody woke up from
                if (step.Kind == StepKind.WaitBegin)
                    step.GoesToWoken = _pending.Count > 0;
            }
            _left = false;
            step.Number = ++_number;
            step.Before = cur?.Tsc ?? 0;
            step.LaneAfter = _lane;
            step.PendingAfter = _pending.ToList();
            _at = step.Tsc;
            _history.Add(step);
            if (_history.Count > 4096)
                _history.RemoveRange(0, 1024);
            return step;
        }

        /// <summary>Back to the step before; null: there is none.</summary>
        public Step? Back()
        {
            if (_history.Count < 2)
                return null;
            _history.RemoveAt(_history.Count - 1);
            var step = _history[_history.Count - 1];
            _number = step.Number;
            _lane = step.LaneAfter;
            _pending = step.PendingAfter.ToList();
            _at = step.Tsc;
            _left = false;
            return step;
        }
    }
}
