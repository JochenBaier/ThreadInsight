// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Windows.Threading;

namespace ThreadInsight.App
{
    /// <summary>
    /// How responsive the window is (the baseline for the responsive page): how long the UI thread's jobs take
    /// (the window answers no input meanwhile: WPF runs a job to its end), how late an input-priority timer gets its turn
    /// (a long job shows as one late tick: a sign of stalls, not a click's delay itself), how often a page comes and how
    /// old its data is then, and the collections. Measured in the viewer itself, when a page is built (it is drawn and
    /// the remote desktop delivers it after).
    /// </summary>
    sealed class UiStats
    {
        // The latest values of a measure (bounded: the window may stay open for days), and how many there were in all.
        sealed class Samples
        {
            const int Keep = 20_000;
            readonly double[] _values = new double[Keep];
            long _count;
            public void Add(double value) => _values[_count++ % Keep] = value;
            public long Count => _count;
            public List<double> Latest() => _values.Take((int)Math.Min(_count, Keep)).ToList();
        }

        readonly Dispatcher _dispatcher;
        readonly Stopwatch _clock = Stopwatch.StartNew();
        // The jobs running (a job can run others inside it: Dispatcher.Invoke, a nested message loop), by identity: a job
        // aborted before it ran must not end the one running.
        readonly List<(DispatcherOperation Operation, long Start, bool Nested)> _running = new List<(DispatcherOperation, long, bool)>();
        readonly Samples _jobs = new Samples();      // ms per UI job (outermost, without jobs inside it)
        readonly Samples _lags = new Samples();      // ms an input-priority timer came late
        readonly Samples _pageGaps = new Samples();  // ms between pages shown
        readonly Samples _pageMs = new Samples();    // ms to build a page
        readonly Samples _ages = new Samples();      // ms from reading the events to the page shown
        readonly Samples _waits = new Samples();     // ms from the update handed to the window to its page begun
        readonly Samples _numbersMs = new Samples();   // ms to put an update's numbers on the page as it is
        readonly Samples _numbersGaps = new Samples(); // ms between numbers shown (a page or the numbers alone)
        readonly Samples _numbersAges = new Samples(); // ms from reading the events to their numbers shown
        double _lastNumbersAt = double.NaN;
        object? _lastNumbersOf; // the update: shown as numbers, then as a page, it is one new set of numbers
        readonly Samples _gcPercent = new Samples(); // the share of each second all threads were paused for collections
        long _pumping;                               // jobs that ran others inside (a nested message loop): not timed
        double _busyMs, _lastPageAt = double.NaN, _longestMs;
        string _longest = "";
        readonly DispatcherTimer _probe;
        double _probeDue;
        const double ProbeMs = 50;
        double _lastGcSample;
        TimeSpan _gcPausedAt; // GC.GetTotalPauseDuration at the last sample
        readonly TimeSpan _gcPausedAtStart = GC.GetTotalPauseDuration();
        readonly int[] _gcAtStart = { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };

        public UiStats(Dispatcher dispatcher)
        {
            _dispatcher = dispatcher;
            dispatcher.Hooks.OperationStarted += (s, e) => Started(e.Operation);
            dispatcher.Hooks.OperationCompleted += (s, e) => Ended(e.Operation);
            dispatcher.Hooks.OperationAborted += (s, e) => Ended(e.Operation);
            _probe = new DispatcherTimer(DispatcherPriority.Input, dispatcher) { Interval = TimeSpan.FromMilliseconds(ProbeMs) };
            _probe.Tick += OnProbe;
            _probeDue = Now + ProbeMs;
            _probe.Start();
            _gcPausedAt = _gcPausedAtStart;
        }

        double Now => _clock.Elapsed.TotalMilliseconds;

        void Started(DispatcherOperation operation)
        {
            if (!_dispatcher.CheckAccess())
                return;
            if (_running.Count > 0)
                _running[_running.Count - 1] = (_running[_running.Count - 1].Operation, _running[_running.Count - 1].Start, true);
            _running.Add((operation, Stopwatch.GetTimestamp(), false));
        }

        void Ended(DispatcherOperation operation)
        {
            if (!_dispatcher.CheckAccess())
                return; // aborted from another thread: never started here
            int at = _running.FindLastIndex(r => ReferenceEquals(r.Operation, operation));
            if (at < 0)
                return; // aborted before it ran
            var (_, start, nested) = _running[at];
            _running.RemoveRange(at, _running.Count - at);
            if (at > 0)
                return; // inside another job
            if (nested)
            {
                _pumping++; // it waited in a message loop of its own meanwhile: its time is not one block
                return;
            }
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            _jobs.Add(ms);
            _busyMs += ms;
            if (ms > _longestMs)
            {
                _longestMs = ms;
                _longest = $"{operation.Priority}";
            }
        }

        void OnProbe(object? sender, EventArgs e)
        {
            double now = Now;
            _lags.Add(Math.Max(0, now - _probeDue));
            _probeDue = now + ProbeMs;
            if (now - _lastGcSample >= 1000)
            {
                // .NET 10: the time the collections paused all threads (on .NET Framework the "% Time in GC" counter only
                // gave the last collection's share).
                var paused = GC.GetTotalPauseDuration();
                if (_lastGcSample > 0)
                    _gcPercent.Add((paused - _gcPausedAt).TotalMilliseconds * 100 / (now - _lastGcSample));
                _gcPausedAt = paused;
                _lastGcSample = now;
            }
        }

        /// <summary>An update's numbers were put on the page as it is (no page built).</summary>
        public void NumbersShown(object update, double ms, long stateAt)
        {
            _numbersMs.Add(ms);
            Numbers(update, stateAt);
        }

        void Numbers(object update, long stateAt)
        {
            if (ReferenceEquals(update, _lastNumbersOf))
                return;
            _lastNumbersOf = update;
            double now = Now;
            if (!double.IsNaN(_lastNumbersAt))
                _numbersGaps.Add(now - _lastNumbersAt);
            _lastNumbersAt = now;
            if (stateAt > 0)
                _numbersAges.Add((DateTime.UtcNow.ToFileTimeUtc() - stateAt) / 1e4);
        }

        /// <summary>A page was built from an update: how long it took, and the update's times (FILETIME UTC).</summary>
        public void PageShown(object update, double buildMs, long stateAt, long handedAt)
        {
            Numbers(update, stateAt);
            double now = Now;
            if (!double.IsNaN(_lastPageAt))
                _pageGaps.Add(now - _lastPageAt);
            _lastPageAt = now;
            _pageMs.Add(buildMs);
            long utc = DateTime.UtcNow.ToFileTimeUtc();
            if (stateAt > 0)
                _ages.Add((utc - stateAt) / 1e4);
            if (handedAt > 0)
                _waits.Add(Math.Max(0, (utc - handedAt) / 1e4 - buildMs));
        }

        static string Spread(Samples samples, string unit = "ms")
        {
            if (samples.Count == 0)
                return "none";
            var sorted = samples.Latest();
            sorted.Sort();
            double At(double q) => sorted[Math.Min(sorted.Count - 1, Math.Max(0, (int)Math.Ceiling(q * sorted.Count) - 1))];
            return $"{samples.Count} times{(samples.Count > sorted.Count ? $" (of the last {sorted.Count:N0})" : "")}: median {At(0.5):N0} {unit}, " +
                $"95 % {At(0.95):N0}, 99 % {At(0.99):N0}, most {sorted[sorted.Count - 1]:N0}";
        }

        /// <summary>The numbers so far, as text (written next to a snapshot: file.ui.txt).</summary>
        public string Describe()
        {
            double seconds = Math.Max(0.001, Now / 1000);
            var text = new StringBuilder();
            text.AppendLine($"in {seconds:N0} s; measured in the viewer when a page is built (drawn and delivered by the remote desktop after)");
            text.AppendLine($"UI jobs: {Spread(_jobs)}; busy {_busyMs / 10 / seconds:N0} % of the time; " +
                $"{_jobs.Latest().Count(j => j > 100):N0} over 100 ms, {_jobs.Latest().Count(j => j > 1000):N0} over 1 s; the longest {_longestMs:N0} ms ({_longest}); " +
                $"{_pumping:N0} with a message loop inside, not timed");
            text.AppendLine($"input-priority timer late (a stall shows once, as its length): {Spread(_lags)}");
            text.AppendLine($"pages: built {Spread(_pageMs)}");
            text.AppendLine($"pages: one after another {Spread(_pageGaps)}");
            text.AppendLine($"pages: the events they show read before {Spread(_ages)}");
            text.AppendLine($"pages: the update waited for the window {Spread(_waits)}");
            text.AppendLine($"numbers alone (the page as it is): put on {Spread(_numbersMs)} (drawn after)");
            text.AppendLine($"numbers (a page or alone): one after another {Spread(_numbersGaps)}");
            text.AppendLine($"numbers: the events they show read before {Spread(_numbersAges)}");
            text.AppendLine($"garbage collections: gen0 {GC.CollectionCount(0) - _gcAtStart[0]:N0}, gen1 {GC.CollectionCount(1) - _gcAtStart[1]:N0}, " +
                $"gen2 {GC.CollectionCount(2) - _gcAtStart[2]:N0}; all threads paused for them " +
                $"{(GC.GetTotalPauseDuration() - _gcPausedAtStart).TotalMilliseconds:N0} ms " +
                $"({(GC.GetTotalPauseDuration() - _gcPausedAtStart).TotalMilliseconds / 10 / seconds:N1} % of the time); per second: " +
                (_gcPercent.Count == 0 ? "not measured" : Spread(_gcPercent, "%")));
            return text.ToString();
        }
    }
}
