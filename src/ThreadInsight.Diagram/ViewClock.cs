// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;

namespace ThreadInsight.Diagram
{
    /// <summary>
    /// "Now" for the views: the time, or the moment the process ended. A process that ended keeps
    /// its last state; its waits must not grow afterwards (they would all turn red), and nothing in
    /// it runs or pulses any more.
    /// </summary>
    public static class ViewClock
    {
        public static DateTime? EndedAt { get; set; }

        // The moment the page shows (its update's read): how long a thread waits, or since a call was last seen, is measured
        // to it, not to when the page is drawn (a 12 ms wait read 1.2 s on a page drawn 1.2 s later, and grew while frozen).
        // Null: not known (the time now).
        public static DateTime? StateAt { get; set; }

        public static DateTime Now => EndedAt is DateTime ended && (StateAt == null || ended < StateAt) ? ended : StateAt ?? DateTime.Now;

        public static bool Ended => EndedAt != null;
    }
}
