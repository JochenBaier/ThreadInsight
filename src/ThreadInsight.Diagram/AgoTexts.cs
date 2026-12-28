// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;

namespace ThreadInsight.Diagram
{
    /// <summary>
    /// "ago" texts: none while a function was called within the last 10 s (any text changing with
    /// every update looked like calls); after that in whole 10 s ("10 s ago", "20 s ago", ...), from a
    /// minute on in minutes, then hours: it changes every 10 s at most.
    /// </summary>
    static class AgoTexts
    {
        const double QuietMs = 10_000;

        public static string Of(double ms)
        {
            if (double.IsNaN(ms) || ms < QuietMs)
                return "";
            if (ms < 60_000)
                return $"{Math.Floor(ms / QuietMs) * 10:0} s ago".PadLeft(8, '\u2007');
            return ViewText.Elapsed(ms) + " ago";
        }
    }
}
