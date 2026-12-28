// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace ThreadInsight.Core
{
    /// <summary>Time per named part of the analysis, summed (for the offline benchmark: where an update's time goes).</summary>
    public static class Perf
    {
        static readonly Dictionary<string, (long Ticks, long Count)> s_parts = new Dictionary<string, (long, long)>();
        public static bool On = Environment.GetEnvironmentVariable("THREADINSIGHT_PERF") != null;

        public readonly struct Scope : IDisposable
        {
            readonly string? _name;
            readonly long _start;
            public Scope(string name)
            {
                _name = On ? name : null;
                _start = On ? Stopwatch.GetTimestamp() : 0;
            }
            public void Dispose()
            {
                if (_name == null)
                    return;
                long ticks = Stopwatch.GetTimestamp() - _start;
                lock (s_parts)
                {
                    s_parts.TryGetValue(_name, out var p);
                    s_parts[_name] = (p.Ticks + ticks, p.Count + 1);
                }
            }
        }

        public static Scope Time(string name) => new Scope(name);

        /// <summary>Adds time measured by hand (Stopwatch ticks): parts of a recursive function without its recursion.</summary>
        public static void AddTicks(string name, long ticks)
        {
            if (!On)
                return;
            lock (s_parts)
            {
                s_parts.TryGetValue(name, out var p);
                s_parts[name] = (p.Ticks + ticks, p.Count + 1);
            }
        }

        public static long Now => On ? Stopwatch.GetTimestamp() : 0;

        // Timers per call tree node (millions an update): only with THREADINSIGHT_PERF_DETAIL too, they cost seconds themselves.
        public static readonly bool Detail = On && Environment.GetEnvironmentVariable("THREADINSIGHT_PERF_DETAIL") != null;
        public static long DetailNow => Detail ? Stopwatch.GetTimestamp() : 0;
        public static Scope TimeDetail(string name) => Detail ? new Scope(name) : default;
        public static void AddDetail(string name, long ticks)
        {
            if (Detail)
                AddTicks(name, ticks);
        }
        public static void CountDetail(string name, long n)
        {
            if (Detail)
                Count(name, n);
        }

        public static void Count(string name, long n)
        {
            if (!On)
                return;
            lock (s_parts)
            {
                s_parts.TryGetValue(name, out var p);
                s_parts[name] = (p.Ticks, p.Count + n);
            }
        }

        public static string Report()
        {
            lock (s_parts)
                return string.Join(Environment.NewLine, s_parts.OrderByDescending(p => p.Value.Ticks)
                    .Select(p => $"  {p.Value.Ticks * 1000.0 / Stopwatch.Frequency,10:N0} ms  x{p.Value.Count,-9:N0} {p.Key}")) +
                    (AllocationSampler.Instance is { } allocations ? Environment.NewLine + allocations.Report() : "");
        }
    }
}
