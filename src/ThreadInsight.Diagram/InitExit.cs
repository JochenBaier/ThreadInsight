// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using ThreadInsight.Core;

namespace ThreadInsight.Diagram
{
    /// <summary>
    /// What a thread runs outside its entry function: before main the global objects' constructors
    /// (dynamic initializers, also a dll's while it loads), after main their destructors. Each can do
    /// something that matters (read a file, start a thread, wait) where it is hard to see; the
    /// parallel stacks page shows them only while a thread is in one.
    /// </summary>
    public sealed class InitExitCall
    {
        public string Module { get; internal set; } = "";   // the exe or dll of its code ("app.exe")
        public string Thread { get; internal set; } = "";   // the thread kind it ran on
        public bool AfterMain { get; internal set; }        // false: before the entry (a constructor), true: after it (a destructor)
        public CallTreeNode Node { get; internal set; } = null!;
        public bool HereNow { get; internal set; }          // a thread is in it now (an exit that waits)
        public int Copies { get; internal set; } = 1;       // the same initializer in several nodes (a header's static variable: one per .cc that includes it)
        public IReadOnlyList<string> OsCalls { get; internal set; } = Array.Empty<string>(); // the OS calls it makes, by name
        public IReadOnlyList<OsKind> OsKinds { get; internal set; } = Array.Empty<OsKind>(); // what they do
        public IReadOnlyList<string> Endpoints { get; internal set; } = Array.Empty<string>(); // what they read and write ("socket …", a file)
        /// <summary>The calls of all its copies (Copies > 1: Node is the slowest copy, its time stands for them).</summary>
        public long TotalCalls { get; internal set; }
        /// <summary>What it does, short (File I/O, Network, Waits, Starts threads, …), for the window's Activity column.</summary>
        public string Activity
        {
            get
            {
                var parts = new List<string>();
                // Network endpoints by their names' prefixes (OsHandle.Endpoint): sockets, servers' clients, UDP, web requests.
                static bool Net(string e) => e.StartsWith("socket ", StringComparison.Ordinal) || e.StartsWith("clients on", StringComparison.Ordinal) ||
                    e.StartsWith("udp ", StringComparison.Ordinal) || e.StartsWith("web ", StringComparison.Ordinal);
                bool net = Endpoints.Any(Net) || OsKinds.Contains(OsKind.Accept) || OsKinds.Contains(OsKind.Connect);
                bool io = OsKinds.Any(k => k == OsKind.Read || k == OsKind.Write || k == OsKind.Open || k == OsKind.Flush || k == OsKind.Control);
                if (io && (!net || Endpoints.Any(e => !Net(e))))
                    parts.Add("File I/O");
                if (net)
                    parts.Add("Network");
                if (OsKinds.Contains(OsKind.Start))
                    parts.Add("Starts threads");
                if (OsKinds.Any(k => k == OsKind.Wait || k == OsKind.Lock || k == OsKind.Poll || k == OsKind.Message))
                    parts.Add("Waits");
                if (OsKinds.Contains(OsKind.Sleep))
                    parts.Add("Sleeps");
                if (OsKinds.Contains(OsKind.Signal))
                    parts.Add("Signals");
                return string.Join(", ", parts);
            }
        }
        /// <summary>Its time per call in ms (NaN: not known, its start was not recorded).</summary>
        public double Ms => Node.AverageMs;
        /// <summary>Worth a look: it takes a millisecond or more, makes OS calls, or a thread is in it.</summary>
        public bool Notable => HereNow || OsCalls.Count > 0 || !double.IsNaN(Ms) && Ms >= 1;
    }

    public static class InitExit
    {
        /// <summary>The calls of all threads outside their entries, and the global objects' constructors and destructors wherever
        /// they ran, in the order they ran.</summary>
        public static List<InitExitCall> Collect(StoryView story)
        {
            var result = new List<InitExitCall>();
            void Add(CallTreeNode c, string thread, bool after, HashSet<int> onStack)
            {
                var nodes = Below(c).ToList();
                string module = c.Module.Length > 0 && !c.IsLibrary ? c.Module
                    : nodes.FirstOrDefault(n => !n.IsLibrary && n.Os == OsKind.None && n.Module.Length > 0)?.Module ?? c.Module;
                result.Add(new InitExitCall
                {
                    Module = module, Thread = thread, AfterMain = after, Node = c,
                    HereNow = nodes.Any(n => onStack.Contains(n.Id)),
                    OsCalls = nodes.Where(n => n.Os != OsKind.None).Select(n => n.Function).Distinct().ToList(),
                    OsKinds = nodes.Where(n => n.Os != OsKind.None).Select(n => n.Os).Distinct().ToList(),
                    Endpoints = nodes.SelectMany(n => n.Endpoints).Distinct().ToList(),
                });
            }
            static bool IsDestructor(CallTreeNode n) => n.Function.IndexOf("atexit destructor", StringComparison.Ordinal) >= 0;
            var index = ParallelStacksView.Index(story);
            foreach (var t in story.CallTrees.Where(t => t.HasTree))
            {
                var onStack = new HashSet<int>(t.PerThread.SelectMany(p => p.Current));
                // A global object's constructor or destructor that is a tree of its own (the loader runs them on the main thread, not
                // below main): before main, its destructor (a dynamic atexit destructor) after it.
                if (!t.Root.NoFunction && IsStaticInit(t.Root.Function))
                {
                    Add(t.Root, t.Thread, IsDestructor(t.Root), onStack);
                    continue;
                }
                // Its entry: a thread's own function, called once (a callback thread's calls outside
                // its entry are its other callbacks, not an exit).
                var entry = t.Root.NoFunction ? null : t.Root;
                bool entryOnce = entry == null || entry.Count <= 1;
                var listed = new HashSet<CallTreeNode>();
                foreach (var c in t.Root.Calls)
                {
                    bool outside = c.Key.StartsWith(t.Thread + "/[before]/", StringComparison.Ordinal) ||
                        c.Key.StartsWith(t.Thread + "/[outside]/", StringComparison.Ordinal);
                    if (!outside || !entryOnce && !c.OfStartup || entry == null || c.Os != OsKind.None || IsStaticInit(c.Function))
                        continue;
                    // Before or after the entry: by when it was first seen (a tree's node ids grow).
                    bool after = c.Id > entry.Id;
                    // Library code only (the C runtime's or std::thread's start of a thread): not the program's.
                    if (Below(c).All(n => n.IsLibrary && n.Os == OsKind.None))
                        continue;
                    listed.Add(c);
                    Add(c, t.Thread, after, onStack);
                }
                // The global objects' constructors and destructors wherever they are: a DLL's run in the call that loads it
                // (LoadLibrary, in main or anywhere below it), or on a thread whose entry is called again and again (a program
                // without Thread::Insight that calls into the DLL). The outermost ones, not again inside a call listed above.
                if (!index.TreeStart.TryGetValue(t, out int at) || !index.Order.TryGetValue(t.Thread, out var order))
                    continue;
                var init = index.StaticInit[t.Thread];
                var ends = index.Ends[t.Thread];
                for (int end = ends[at]; at < end;)
                {
                    if (init[at])
                        Add(order[at], t.Thread, IsDestructor(order[at]), onStack);
                    at = init[at] || listed.Contains(order[at]) ? ends[at] : at + 1;
                }
            }
            // Threads that ran nothing else: they have no tree.
            var nowhere = new HashSet<int>();
            foreach (var c in story.StartupCalls)
                Add(c, "", IsDestructor(c), nowhere);
            // One entry per function and phase: a header's static variable has a copy in each .cc that includes
            // it (MariaDB: 4,998 nodes of about 120 functions). The slowest copy stands for them.
            var merged = new List<InitExitCall>();
            foreach (var g in result.GroupBy(c => (c.Module.ToLowerInvariant(), c.Thread, c.AfterMain, c.Node.Function)))
            {
                var copies = g.ToList();
                var slowest = copies.OrderByDescending(c => double.IsNaN(c.Ms) ? -1 : c.Ms).First();
                slowest.Copies = copies.Count;
                slowest.HereNow = copies.Any(c => c.HereNow);
                slowest.OsCalls = copies.SelectMany(c => c.OsCalls).Distinct().ToList();
                slowest.OsKinds = copies.SelectMany(c => c.OsKinds).Distinct().ToList();
                slowest.Endpoints = copies.SelectMany(c => c.Endpoints).Distinct().ToList();
                slowest.TotalCalls = copies.Sum(c => c.Node.Count);
                merged.Add(slowest);
            }
            return merged.OrderBy(c => c.Node.Id).ToList();
        }

        static IEnumerable<CallTreeNode> Below(CallTreeNode n)
        {
            yield return n;
            foreach (var c in n.Calls)
                foreach (var d in Below(c))
                    yield return d;
        }

        /// <summary>A count per module (for its button on the parallel stacks page).</summary>
        public static Dictionary<string, int> CountByModule(List<InitExitCall> calls) =>
            calls.GroupBy(c => ModuleKey(c.Module), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        /// <summary>A module's name without its extension: a function's module is "app", a page's band "app.exe".</summary>
        /// <summary>A global object's constructor or destructor (the compiler's function: "dynamic initializer for 'x'").</summary>
        public static bool IsStaticInit(string function) =>
            function.IndexOf("dynamic initializer for", StringComparison.Ordinal) >= 0 || function.IndexOf("dynamic atexit destructor for", StringComparison.Ordinal) >= 0;

        public static string ModuleKey(string module) => System.IO.Path.GetFileNameWithoutExtension(module);

        /// <summary>The global object a constructor or destructor is for ("g_config" of "`dynamic initializer for 'g_config''");
        /// its kind: an initializer or a destructor. Null: not one (a function the CRT's table calls directly).</summary>
        public static (string Name, bool Destructor)? ObjectOf(string function)
        {
            foreach (var (prefix, destructor) in new[] { ("dynamic initializer for '", false), ("dynamic atexit destructor for '", true) })
            {
                int at = function.IndexOf(prefix, StringComparison.Ordinal);
                if (at < 0)
                    continue;
                int start = at + prefix.Length;
                int end = function.IndexOf('\'', start);
                if (end > start)
                    return (function.Substring(start, end - start), destructor);
            }
            return null;
        }

        public static string Ms(double ms) => double.IsNaN(ms) ? "time unknown"
            : ms >= 1000 ? (ms / 1000).ToString("0.0", CultureInfo.InvariantCulture) + " s"
            : ms.ToString(ms >= 10 ? "0" : "0.###", CultureInfo.InvariantCulture) + " ms";

        /// <summary>As text, a line per call (for the page's text and the tests), names through name.</summary>
        public static void Describe(StringBuilder text, List<InitExitCall> calls, Func<CallTreeNode, string> name, Func<string, string> module)
        {
            foreach (var g in calls.GroupBy(c => c.Module, StringComparer.OrdinalIgnoreCase))
                foreach (bool after in new[] { false, true })
                {
                    var phase = g.Where(c => c.AfterMain == after).ToList();
                    if (phase.Count == 0)
                        continue;
                    text.AppendLine($"init/exit of {module(g.Key)}, {(after ? "after" : "before")} main ({phase.Count}):");
                    foreach (var c in phase)
                        text.AppendLine($"  {name(c.Node)}  x{c.Node.Count}{(c.Copies > 1 ? $" in {c.Copies} places" : "")}  {Ms(c.Ms)}" +
                            (c.OsCalls.Count > 0 ? "  OS: " + string.Join(", ", c.OsCalls) : "") +
                            (c.HereNow ? "  [a thread is here now]" : "") + (c.Notable ? "  *" : ""));
                }
        }
    }
}
