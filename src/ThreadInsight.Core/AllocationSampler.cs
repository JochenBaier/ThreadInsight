// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Linq;

namespace ThreadInsight.Core
{
    /// <summary>
    /// THREADINSIGHT_ALLOC=1 (with THREADINSIGHT_PERF): what the viewer allocates, by type, from the runtime's allocation ticks (one about
    /// every 100 KB). For finding where its garbage comes from without a profiler; its text goes into the perf report.
    /// </summary>
    sealed class AllocationSampler : EventListener
    {
        public static readonly AllocationSampler? Instance =
            Environment.GetEnvironmentVariable("THREADINSIGHT_ALLOC") != null ? new AllocationSampler() : null;

        readonly Dictionary<string, long> _bytes = new Dictionary<string, long>(StringComparer.Ordinal);

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1); // GC
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventName == null || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal) || e.PayloadNames == null)
                return;
            int type = e.PayloadNames.IndexOf("TypeName"), amount = e.PayloadNames.IndexOf("AllocationAmount64");
            if (amount < 0)
                amount = e.PayloadNames.IndexOf("AllocationAmount");
            if (type < 0 || amount < 0)
                return;
            string name = e.Payload![type] as string ?? "?";
            long bytes = Convert.ToInt64(e.Payload[amount]);
            lock (_bytes)
                _bytes[name] = (_bytes.TryGetValue(name, out long b) ? b : 0) + bytes;
        }

        public string Report()
        {
            lock (_bytes)
            {
                long all = Math.Max(1, _bytes.Values.Sum());
                return "allocated by type (sampled):" + Environment.NewLine + string.Join(Environment.NewLine,
                    _bytes.OrderByDescending(b => b.Value).Take(30).Select(b => $"  {b.Value / 1e6,10:N0} MB {b.Value * 100.0 / all,5:N1} %  {b.Key}"));
            }
        }
    }
}
