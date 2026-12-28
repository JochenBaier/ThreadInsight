// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Linq;

namespace ThreadInsight.Core
{
    public enum IoNodeKind { Folder, Group, End, Function }

    /// <summary>A line of the I/O panel's tree: a folder, a group (Network), a file or connection, a function that uses it.</summary>
    public sealed class IoNode
    {
        public IoNode(IoNodeKind kind, string name, string key, string full, IoEndKind end = IoEndKind.File)
        {
            Kind = kind;
            Name = name;
            Key = key;
            Full = full;
            End = end;
        }
        public IoNodeKind Kind { get; }
        public IoEndKind End { get; }              // what is in it, or what it is
        public string Name { get; internal set; }  // "orders.csv"; folders with only one folder in them share a line: "C:\shop"
        public string Key { get; internal set; }   // the same line at the next update
        public string Full { get; internal set; }  // "C:\shop\data\orders.csv"
        public List<IoNode> Children { get; } = new List<IoNode>();
        public long Reads { get; set; }
        public long Writes { get; set; }
        /// <summary>A function's: what the panel shows it from.</summary>
        public object? Use { get; set; }

        /// <summary>Reads and writes of all that is in it (a function's own stay).</summary>
        public void Sum()
        {
            if (Kind == IoNodeKind.Function)
                return;
            foreach (var c in Children)
                c.Sum();
            Reads = Children.Sum(c => c.Reads);
            Writes = Children.Sum(c => c.Writes);
        }

        public IEnumerable<IoNode> All() => new[] { this }.Concat(Children.SelectMany(c => c.All()));
    }

    /// <summary>
    /// A box's files as folders, as a file explorer shows them; pipes, the console and the network below. The functions are
    /// under each file.
    /// </summary>
    public static class IoTree
    {
        /// <summary>The tree's first level, summed up. Each end once, with its functions as its children.</summary>
        public static List<IoNode> Build(IEnumerable<IoNode> ends)
        {
            var top = new IoNode(IoNodeKind.Folder, "", "", "");
            var folders = new Dictionary<string, IoNode>(StringComparer.OrdinalIgnoreCase) { [""] = top };
            var groups = new Dictionary<IoEndKind, List<IoNode>>();
            foreach (var end in ends)
            {
                int cut = end.End == IoEndKind.File ? end.Full.LastIndexOf('\\') : -1;
                if (cut > 0)
                {
                    end.Name = end.Full.Substring(cut + 1);
                    Folder(end.Full.Substring(0, cut), folders).Children.Add(end);
                }
                else
                {
                    if (!groups.TryGetValue(end.End, out var group))
                        groups[end.End] = group = new List<IoNode>();
                    group.Add(end);
                }
            }
            // A drive is no line of its own: its folders are ("C:\shop"), with files directly in it also the drive.
            foreach (var drive in top.Children.Where(f => f.Name.EndsWith(":", StringComparison.Ordinal)).ToList())
            {
                foreach (var f in drive.Children.Where(c => c.Kind == IoNodeKind.Folder).ToList())
                {
                    f.Name = f.Full;
                    drive.Children.Remove(f);
                    top.Children.Add(f);
                }
                if (drive.Children.Count == 0)
                    top.Children.Remove(drive);
            }
            foreach (var f in top.Children)
                Join(f);
            Sort(top);
            var result = top.Children;
            foreach (var g in groups.OrderBy(g => g.Key))
            {
                var sorted = g.Value.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
                if (g.Key != IoEndKind.Pipe && g.Key != IoEndKind.Network)
                {
                    result.AddRange(sorted); // the console, a device: one line each, no group around it
                    continue;
                }
                string name = g.Key == IoEndKind.Pipe ? "Pipes" : "Network";
                var group = new IoNode(IoNodeKind.Group, name, "group:" + name, name, g.Key);
                group.Children.AddRange(sorted);
                result.Add(group);
            }
            foreach (var n in result)
                n.Sum();
            return result;
        }

        static IoNode Folder(string path, Dictionary<string, IoNode> folders)
        {
            if (folders.TryGetValue(path, out var known))
                return known;
            // A share is the first level of its paths: "\\server\share".
            int cut = path.LastIndexOf('\\');
            if (path.StartsWith(@"\\", StringComparison.Ordinal) && path.Count(c => c == '\\') <= 3)
                cut = -1;
            var node = new IoNode(IoNodeKind.Folder, path.Substring(cut + 1), "folder:" + path.ToUpperInvariant(), path);
            Folder(cut > 0 ? path.Substring(0, cut) : "", folders).Children.Add(node);
            return folders[path] = node;
        }

        // A folder with nothing but one folder in it: both on one line.
        static void Join(IoNode folder)
        {
            while (folder.Children.Count == 1 && folder.Children[0].Kind == IoNodeKind.Folder)
            {
                var only = folder.Children[0];
                folder.Name += "\\" + only.Name;
                folder.Key = only.Key;
                folder.Full = only.Full;
                folder.Children.Clear();
                folder.Children.AddRange(only.Children);
            }
            foreach (var c in folder.Children)
                if (c.Kind == IoNodeKind.Folder)
                    Join(c);
        }

        static void Sort(IoNode folder)
        {
            if (folder.Kind != IoNodeKind.Folder)
                return; // the functions: as the box has them
            var sorted = folder.Children.OrderBy(c => c.Kind).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
            folder.Children.Clear();
            folder.Children.AddRange(sorted);
            foreach (var c in sorted)
                Sort(c);
        }
    }
}
