// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Globalization;
using ThreadInsight.Core;

namespace ThreadInsight.Diagram
{
    /// <summary>Texts the pages share: short function names, how long something took or is ago.</summary>
    static class ViewText
    {
        /// <summary>"Class::method" without namespaces and template arguments.</summary>
        // Kept per name: a box's rows are named anew on every update (Godot's main thread: 200,000 rows, 1.2 s of a page's
        // build went to taking the names apart). As many as the program has functions.
        // A split thread's box ("Player::run · T 1234"): its kind's short name and the thread's own name, else its id (not kept:
        // a thread may name itself later).
        internal static string Short(string name) =>
            ThreadCallTree.IsSplitName(name, out var kind, out uint thread) ? $"{Short(kind)} · {ThreadNames.Of(thread) ?? $"T {thread}"}"
            : s_short.GetOrAdd(name, MakeShort);

        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> s_short =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// As Short, with the template arguments kept ("probe&lt;17&gt;", "Pool&lt;Job&gt;::push"): functions that read the
        /// same when short told apart.
        /// </summary>
        internal static string ShortWithArguments(string name)
        {
            // The last two parts at template depth 0 (class and function); the namespaces before them left out.
            int depth = 0, last = -1, before = -1;
            for (int i = 0; i + 1 < name.Length; i++)
            {
                char c = name[i];
                if (c == '<' || c == '(')
                    depth++;
                else if ((c == '>' || c == ')') && depth > 0)
                    depth--;
                else if (depth == 0 && c == ':' && name[i + 1] == ':')
                {
                    before = last;
                    last = i;
                    i++;
                }
            }
            return before >= 0 ? name.Substring(before + 2) : last >= 0 && Short(name).Contains("::") ? name : last >= 0 ? name.Substring(last + 2) : name;
        }

        static string MakeShort(string name)
        {
            FunctionInfo.SplitClass(FunctionInfo.WithoutTemplateArguments(name), out var cls, out var method);
            if (cls == null)
                return method;
            FunctionInfo.SplitClass(cls, out _, out var last);
            return $"{last}::{method}";
        }

        /// <summary>"20 ms", "4.2 s", "2 min", "3 h": how long ago.</summary>
        internal static string Since(DateTime time) => Elapsed(Math.Max(0, (ViewClock.Now - time).TotalMilliseconds));

        /// <summary>
        /// "  3 ms", " 42 ms", "4.2 s", "12 min": the number padded with figure spaces (as wide as a
        /// digit), so the text does not jump while it counts.
        /// </summary>
        internal static string Elapsed(double ms) =>
            ms < 1000 ? PadNumber($"{ms:0}", 3) + " ms" :
            ms < 60_000 ? PadNumber((ms / 1000).ToString("0.0", CultureInfo.CurrentCulture), 4) + " s" :
            ms < 3_600_000 ? PadNumber($"{ms / 60_000:0}", 2) + " min" : PadNumber($"{ms / 3_600_000:0}", 2) + " h";

        static string PadNumber(string number, int width) => new string(' ', Math.Max(0, width - number.Length)) + number;
    }
}
