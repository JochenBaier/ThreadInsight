// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ThreadInsight.Core
{
    /// <summary>What an OS call read from or wrote to: its files one by one, sockets, pipes.</summary>
    public enum IoEndKind { File, Other, Pipe, Console, Network }

    /// <summary>One file (or connection, pipe, ...) an OS call used, and how many of its calls did.</summary>
    public sealed class EndCalls
    {
        internal EndCalls(IoEndKind kind, string name, string endpoint)
        {
            Kind = kind;
            Name = name;
            Endpoint = endpoint;
        }
        public IoEndKind Kind { get; }
        public string Name { get; }      // a file's path ("C:\shop\data\orders.csv"), else as Endpoint
        public string Endpoint { get; }  // as the call tree names it: "files data\*.csv", "socket 127.0.0.1:102"
        public long Count { get; internal set; }
        internal ulong LastTsc;
        internal EndCalls Copy() => (EndCalls)MemberwiseClone();
    }

    /// <summary>The files and connections of an OS call as they were at an update.</summary>
    public sealed class CallEndsNow
    {
        public static readonly CallEndsNow None = new CallEndsNow(Array.Empty<EndCalls>(), 0, 0);
        internal CallEndsNow(IReadOnlyList<EndCalls> ends, long earlierCalls, int version)
        {
            Ends = ends;
            EarlierCalls = earlierCalls;
            Version = version;
        }
        public IReadOnlyList<EndCalls> Ends { get; }
        /// <summary>Its calls to files used so long ago that they are not kept one by one.</summary>
        public long EarlierCalls { get; }
        /// <summary>Another number: other files than before (not only other counts).</summary>
        public int Version { get; }
    }

    // The calls of an OS call's node per file or connection. It keeps the last Max of them: a program that writes a new file
    // every second goes on for days.
    sealed class CallEnds
    {
        internal const int Max = 4000;
        readonly Dictionary<string, EndCalls> _ends = new Dictionary<string, EndCalls>(StringComparer.Ordinal);
        EndCalls? _last;          // most calls use the one before's
        OsHandle? _lastHandle;
        long _earlierCalls;
        int _version;
        CallEndsNow? _now;

        public void Add(OsHandle handle, ulong tsc)
        {
            _now = null;
            if (!ReferenceEquals(handle, _lastHandle) || _last == null)
            {
                string name = handle.Kind == HandleKind.File ? handle.Name : handle.Endpoint;
                if (!_ends.TryGetValue(name, out _last))
                {
                    if (_ends.Count == Max)
                        DropOldest();
                    _ends[name] = _last = new EndCalls(KindOf(handle.Kind), name, handle.Endpoint);
                    _version++;
                }
                _lastHandle = handle;
            }
            _last.Count++;
            _last.LastTsc = Math.Max(_last.LastTsc, tsc);
        }

        /// <summary>Without the calls of one thread (they go to another tree with it).</summary>
        public void TakeOut(CallEnds own)
        {
            _now = null;
            long earlier = own._earlierCalls;
            foreach (var its in own._ends.Values)
            {
                long here = 0;
                if (_ends.TryGetValue(its.Name, out var all))
                {
                    here = Math.Min(all.Count, its.Count);
                    all.Count -= here;
                    if (all.Count == 0)
                    {
                        _ends.Remove(its.Name);
                        _version++;
                    }
                }
                earlier += its.Count - here; // the rest is among the earlier files here (all threads' files: more than one's)
            }
            _earlierCalls = Math.Max(0, _earlierCalls - earlier);
            (_last, _lastHandle) = (null, null);
        }

        public bool Has(string endpoint) => _ends.Values.Any(x => x.Endpoint == endpoint);

        // A quarter at once: not a search for the oldest at every new file.
        void DropOldest()
        {
            foreach (var old in _ends.Values.OrderBy(x => x.LastTsc).Take(Max / 4).ToList())
            {
                _earlierCalls += old.Count;
                _ends.Remove(old.Name);
            }
        }

        // Copies: the tree goes on counting while the page is drawn.
        public CallEndsNow Now => _now ??= new CallEndsNow(_ends.Values.Select(x => x.Copy()).ToArray(), _earlierCalls, _version);

        static IoEndKind KindOf(HandleKind kind) => kind switch
        {
            HandleKind.File => IoEndKind.File,
            HandleKind.Socket => IoEndKind.Network,
            HandleKind.Pipe => IoEndKind.Pipe,
            HandleKind.Console => IoEndKind.Console,
            _ => IoEndKind.Other,
        };
    }
}
