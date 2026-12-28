// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace ThreadInsight.Core
{
    /// <summary>
    /// Between the model and the live process: passes every question on (symbols, OS block, ended
    /// threads) and keeps the answers, so a recording can hold them: a replay asks the same questions
    /// when the process is long gone (Replay). Always there (cheap: the answers are cached anyway), so
    /// a recording started later has everything resolved before it too.
    /// </summary>
    public sealed class RecordTap : ISymbols, IOsState, IDisposable
    {
        readonly ISymbols _symbols;
        readonly OsBlock? _os;
        readonly Func<int, (List<SlotEdge> Edges, uint Generation)?> _endedSlot;

        internal readonly Dictionary<ulong, FunctionSymbol> Symbols = new Dictionary<ulong, FunctionSymbol>();
        internal readonly Dictionary<(string Module, string Name), string?> Classes = new Dictionary<(string, string), string?>();
        // By both functions' address, module and build: a DLL loaded again at the same base has another function at an
        // address; by address alone the answers of two builds overwrote each other.
        internal readonly Dictionary<DistinctionKey, string> Distinctions = new Dictionary<DistinctionKey, string>();
        internal readonly Dictionary<(ulong Handle, ulong Tsc), (bool Known, OsHandle? Handle)> HandleAnswers = new Dictionary<(ulong, ulong), (bool, OsHandle?)>();
        internal readonly Dictionary<uint, string?> ThreadNamesSeen = new Dictionary<uint, string?>();
        // The answers since the last update written (a recording writes them before that update).
        internal readonly List<ulong> NewSymbols = new List<ulong>();
        internal readonly List<(string, string)> NewClasses = new List<(string, string)>();
        internal readonly List<(DistinctionKey Key, string Text)> NewDistinctions = new List<(DistinctionKey, string)>();
        internal readonly List<(ulong, ulong)> NewHandleAnswers = new List<(ulong, ulong)>();
        internal readonly List<uint> NewThreadNames = new List<uint>();
        // This update's answers that change with time.
        internal List<(ulong Base, ulong End)> ChangedModules = new List<(ulong, ulong)>();
        internal IReadOnlyDictionary<ulong, uint> LockOwners = new Dictionary<ulong, uint>();
        internal IReadOnlyDictionary<uint, (uint Creator, ulong[] Frames, bool Loading)> ThreadStarts = new Dictionary<uint, (uint, ulong[], bool)>();
        internal readonly List<(int Slot, (List<SlotEdge> Edges, uint Generation)? Result)> EndedSlots = new List<(int, (List<SlotEdge>, uint)?)>();

        public RecordTap(ISymbols symbols, OsBlock? os, Func<int, (List<SlotEdge> Edges, uint Generation)?> endedSlot)
        {
            _symbols = symbols;
            _os = os;
            _endedSlot = endedSlot;
            ThreadNames.Seen = (id, name) =>
            {
                if (!ThreadNamesSeen.TryGetValue(id, out var known) || known != name)
                {
                    ThreadNamesSeen[id] = name;
                    NewThreadNames.Add(id);
                }
            };
        }

        public bool HasOs => _os != null;

        /// <summary>A recording is being made: the answers about handles are kept (per I/O call: only while recording).</summary>
        public bool Recording { get; set; }
        internal OsBlock? Os => _os;

        /// <summary>Before each update: this update's answers that change with time start empty.</summary>
        public void BeginUpdate()
        {
            ChangedModules = new List<(ulong, ulong)>();
            EndedSlots.Clear();
        }

        // ---- symbols
        public FunctionSymbol Resolve(ulong address)
        {
            var symbol = _symbols.Resolve(address);
            if (!Symbols.TryGetValue(address, out var known) || !ReferenceEquals(known, symbol))
            {
                Symbols[address] = symbol;
                NewSymbols.Add(address);
            }
            return symbol;
        }

        public IReadOnlyList<(ulong Base, ulong End)> TakeChangedModules()
        {
            var changed = _symbols.TakeChangedModules();
            ChangedModules.AddRange(changed);
            return changed;
        }

        public IReadOnlyList<string> ModuleOrder => _symbols.ModuleOrder;

        public string? ClassOfFunction(string module, string name)
        {
            var key = (module, name);
            if (Classes.TryGetValue(key, out var known))
                return known;
            var cls = _symbols.ClassOfFunction(module, name);
            Classes[key] = cls;
            NewClasses.Add(key);
            return cls;
        }

        public string Distinction(FunctionSymbol symbol, FunctionSymbol other)
        {
            var key = DistinctionKey.Of(symbol, other);
            var text = _symbols.Distinction(symbol, other);
            if (!Distinctions.TryGetValue(key, out var known) || known != text)
            {
                Distinctions[key] = text;
                NewDistinctions.Add((key, text)); // with its text: a key answered twice before an update wrote the last text twice
            }
            return text;
        }

        // ---- the OS block
        static readonly Dictionary<ulong, (OsKind, string)> NoApis = new Dictionary<ulong, (OsKind, string)>();
        static readonly Dictionary<ulong, OsHandle> NoHandles = new Dictionary<ulong, OsHandle>();
        public IReadOnlyDictionary<ulong, (OsKind Kind, string Name)> Apis => _os?.Apis ?? NoApis;
        public IReadOnlyDictionary<ulong, OsHandle> Handles => _os?.Handles ?? NoHandles;

        public (bool Known, OsHandle? Handle) HandleAt(ulong handle, ulong tsc)
        {
            var answer = _os?.HandleAt(handle, tsc) ?? (false, null);
            var key = (handle, tsc);
            if (Recording && !HandleAnswers.ContainsKey(key))
            {
                HandleAnswers[key] = answer;
                NewHandleAnswers.Add(key);
            }
            return answer;
        }

        public bool IsMuted(ulong function) => _os?.IsMuted(function) ?? false;
        public bool IsSignal(ulong api) => _os?.IsSignal(api) ?? false;
        public int MutedCount => _os?.MutedCount ?? 0;
        public int MutedMax => _os?.MutedMax ?? 0;

        public LockOwners ReadLockOwners(IReadOnlyCollection<ulong> sections)
        {
            var owners = _os?.ReadLockOwners(sections) ?? new LockOwners(new Dictionary<ulong, uint>(), 0, 0);
            LockOwners = owners.Owner;
            return owners;
        }

        public IReadOnlyDictionary<uint, (uint Creator, ulong[] Frames, bool Loading)> ReadThreadStarts()
        {
            ThreadStarts = _os?.ReadThreadStarts() ?? new Dictionary<uint, (uint, ulong[], bool)>();
            return ThreadStarts;
        }

        // ---- ended threads
        public (List<SlotEdge> Edges, uint Generation)? EndedSlot(int slot)
        {
            var result = _endedSlot(slot);
            EndedSlots.Add((slot, result));
            return result;
        }

        public List<SlotEdge> EndedSlotEdges(int slot) => EndedSlot(slot)?.Edges ?? new List<SlotEdge>();

        /// <summary>The answers written: the next update writes only new ones.</summary>
        internal void Written()
        {
            NewSymbols.Clear();
            NewClasses.Clear();
            NewDistinctions.Clear();
            NewHandleAnswers.Clear();
            // Written: not needed again (replay takes the last answer of a key). Kept, every OS call's answer stayed in
            // memory for the viewer's life, also after the recording stopped.
            HandleAnswers.Clear();
            NewThreadNames.Clear();
        }

        public void Dispose() => ThreadNames.Seen = null;
    }

    /// <summary>What a recording says about the program it was made of.</summary>
    public sealed class RecordingHeader
    {
        public double TscPerSecond;
        public ulong StartTsc;
        public ulong StartFiletime;
        public int Pid;
        public string ProcessName = "";
        public string? StartNote;
        public int MutedMax;
        public bool HasOs;
        public DateTime RecordedAt;
    }

    /// <summary>
    /// A recording (.lvrec): what the model got from the program per update, its events and the
    /// answers of the symbols and the OS block, compressed. A replay runs the same model on it.
    /// Format: header, then tagged records (Tag); an update's answers come before it.
    /// </summary>
    public sealed class RecordingWriter : IDisposable
    {
        internal const string Magic = "LVREC";
        internal const int Version = 1;
        // Distinction (3): by the two addresses only, in older recordings (read still); SymbolDistinction now.
        internal enum Tag : byte { Symbol = 1, Class = 2, Distinction = 3, HandleAnswer = 4, Api = 5, ThreadName = 6, Update = 7, End = 8, SymbolDistinction = 9 }

        readonly FileStream _file;
        readonly BinaryWriter _out;
        readonly Dictionary<(int, ulong, ulong), SlotEdge> _edges = new Dictionary<(int, ulong, ulong), SlotEdge>();
        readonly HashSet<ulong> _muted = new HashSet<ulong>();
        readonly Dictionary<ulong, OsHandle> _handles = new Dictionary<ulong, OsHandle>();
        readonly HashSet<ulong> _apis = new HashSet<ulong>();
        string _moduleOrder = "";
        string _quiet = "";
        int _starts = -1;
        bool _exitWritten;
        byte[]? _events; // this update's events, written before the model changes them

        public string Path { get; }
        public long Updates { get; private set; }
        public long Events { get; private set; }
        public long Bytes => _file.Position;

        public RecordingWriter(string path, RecordingHeader header, RecordTap tap)
        {
            Path = path;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? ".");
            _file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            var head = new BinaryWriter(_file);
            head.Write(Magic);
            head.Write(Version);
            head.Flush();
            _out = new BinaryWriter(new GZipStream(_file, CompressionLevel.Fastest, leaveOpen: true));
            _out.Write(header.TscPerSecond);
            _out.Write(header.StartTsc);
            _out.Write(header.StartFiletime);
            _out.Write(header.Pid);
            _out.Write(header.ProcessName);
            Io.WriteString(_out, header.StartNote);
            _out.Write(header.MutedMax);
            _out.Write(header.HasOs);
            _out.Write(header.RecordedAt.ToFileTimeUtc());
            // Everything answered before the recording began: a replay needs it as well.
            foreach (var a in tap.Symbols.Keys)
                WriteSymbol(a, tap.Symbols[a]);
            foreach (var kv in tap.Classes)
                WriteClass(kv.Key, kv.Value);
            foreach (var kv in tap.Distinctions)
                WriteDistinction(kv.Key, kv.Value);
            foreach (var kv in tap.ThreadNamesSeen)
                WriteThreadName(kv.Key, kv.Value);
            tap.Written();
        }

        /// <summary>Before the model's update: its events as read (the model changes them).</summary>
        public void TakeEvents(IReadOnlyList<SlotEvents>? events)
        {
            var buffer = new MemoryStream();
            using (var w = new BinaryWriter(buffer))
            {
                w.Write(events?.Count ?? 0);
                long count = 0;
                foreach (var slot in events ?? Array.Empty<SlotEvents>())
                {
                    w.Write(slot.Slot);
                    w.Write(slot.ThreadId);
                    w.Write(slot.Generation);
                    w.Write(slot.Lost);
                    w.Write(slot.Events.Length);
                    foreach (var e in slot.Events)
                    {
                        w.Write(e.Tsc);
                        w.Write(e.Function);
                        w.Write(e.Object);
                        w.Write(e.DepthAndKind);
                    }
                    count += slot.Events.Length;
                }
                Events += count;
            }
            _events = buffer.ToArray();
        }

        /// <summary>After the model's update: its answers, then the update.</summary>
        public void WriteUpdate(RecordTap tap, BlockSnapshot snapshot, bool exited, long readAt, ulong readTsc, int recordDepth,
            IReadOnlyList<string> quiet, ProcessExit? exit)
        {
            foreach (var a in tap.NewSymbols)
                WriteSymbol(a, tap.Symbols[a]);
            foreach (var k in tap.NewClasses)
                WriteClass(k, tap.Classes[k]);
            foreach (var (k, text) in tap.NewDistinctions)
                WriteDistinction(k, text);
            foreach (var k in tap.NewHandleAnswers)
                WriteHandleAnswer(k, tap.HandleAnswers[k]);
            foreach (var id in tap.NewThreadNames)
                WriteThreadName(id, tap.ThreadNamesSeen[id]);
            foreach (var kv in tap.Apis.Where(kv => _apis.Add(kv.Key)))
            {
                _out.Write((byte)Tag.Api);
                _out.Write(kv.Key);
                _out.Write((int)kv.Value.Kind);
                _out.Write(kv.Value.Name);
            }
            tap.Written();

            _out.Write((byte)Tag.Update);
            _out.Write(readAt);
            _out.Write(readTsc);
            _out.Write(exited);
            _out.Write(recordDepth);
            // The snapshot: its edges as they changed since the last update.
            _out.Write(snapshot.Time);
            _out.Write(snapshot.SlotsUsed);
            _out.Write(snapshot.ActiveThreads);
            _out.Write(snapshot.OverflowThreads);
            _out.Write(snapshot.Dropped);
            _out.Write(snapshot.Slots.Count);
            foreach (var kv in snapshot.Slots)
            {
                _out.Write(kv.Key);
                _out.Write(kv.Value.ThreadId);
                _out.Write(kv.Value.Generation);
            }
            _out.Write(snapshot.UnavailableSlots.Count);
            foreach (int s in snapshot.UnavailableSlots)
                _out.Write(s);
            var now = new Dictionary<(int, ulong, ulong), SlotEdge>();
            foreach (var e in snapshot.Edges)
                now[(e.Slot, e.Caller, e.Callee)] = e;
            var changed = now.Values.Where(e => !_edges.TryGetValue((e.Slot, e.Caller, e.Callee), out var was) || !Same(was, e)).ToList();
            var gone = _edges.Keys.Where(k => !now.ContainsKey(k)).ToList();
            _out.Write(changed.Count);
            foreach (var e in changed)
                Io.WriteEdge(_out, e);
            _out.Write(gone.Count);
            foreach (var (slot, caller, callee) in gone)
            {
                _out.Write(slot);
                _out.Write(caller);
                _out.Write(callee);
            }
            _edges.Clear();
            foreach (var kv in now)
                _edges[kv.Key] = kv.Value;
            // Its events (read before the model's update).
            _out.Write(_events ?? new byte[4]);
            _events = null;
            // Answers that change with time.
            _out.Write(tap.ChangedModules.Count);
            foreach (var (b, e) in tap.ChangedModules)
            {
                _out.Write(b);
                _out.Write(e);
            }
            string order = string.Join("\n", tap.ModuleOrder);
            _out.Write(order != _moduleOrder);
            if (order != _moduleOrder)
                _out.Write(_moduleOrder = order);
            var muted = tap.Os?.MutedNow() ?? new List<ulong>();
            var mutedNow = new HashSet<ulong>(muted);
            var added = muted.Where(_muted.Add).ToList();
            var removed = _muted.Where(m => !mutedNow.Contains(m)).ToList();
            foreach (var m in removed)
                _muted.Remove(m);
            Io.WriteList(_out, added);
            Io.WriteList(_out, removed);
            _out.Write(tap.LockOwners.Count);
            foreach (var kv in tap.LockOwners)
            {
                _out.Write(kv.Key);
                _out.Write(kv.Value);
            }
            bool starts = tap.ThreadStarts.Count != _starts;
            _out.Write(starts);
            if (starts)
            {
                _starts = tap.ThreadStarts.Count;
                _out.Write(tap.ThreadStarts.Count);
                foreach (var kv in tap.ThreadStarts)
                {
                    _out.Write(kv.Key);
                    _out.Write(kv.Value.Creator);
                    _out.Write(kv.Value.Loading);
                    Io.WriteList(_out, kv.Value.Frames);
                }
            }
            var handles = tap.Handles.Values.Where(h => !_handles.TryGetValue(h.Handle, out var was) || !Same(was, h)).ToList();
            var closed = _handles.Keys.Where(k => !tap.Handles.ContainsKey(k)).ToList();
            _out.Write(handles.Count);
            foreach (var h in handles)
            {
                Io.WriteHandle(_out, h);
                _handles[h.Handle] = h;
            }
            Io.WriteList(_out, closed);
            foreach (var k in closed)
                _handles.Remove(k);
            _out.Write(tap.EndedSlots.Count);
            foreach (var (slot, result) in tap.EndedSlots)
            {
                _out.Write(slot);
                _out.Write(result != null);
                if (result is var (edges, generation))
                {
                    _out.Write(generation);
                    _out.Write(edges.Count);
                    foreach (var e in edges)
                        Io.WriteEdge(_out, e);
                }
            }
            string q = string.Join("\n", quiet);
            _out.Write(q != _quiet);
            if (q != _quiet)
                _out.Write(_quiet = q);
            bool writeExit = exit != null && !_exitWritten;
            _out.Write(writeExit);
            if (writeExit)
            {
                _exitWritten = true;
                _out.Write(exit!.Code.HasValue);
                _out.Write(exit.Code ?? 0);
                _out.Write(exit.Time.ToFileTime());
            }
            Updates++;
        }

        static bool Same(SlotEdge a, SlotEdge b) => a.Count == b.Count && a.Ticks == b.Ticks && a.ThreadId == b.ThreadId && a.LastObject == b.LastObject;
        static bool Same(OsHandle a, OsHandle b) => a.Name == b.Name && a.Kind == b.Kind && a.Accepted == b.Accepted && a.LocalPort == b.LocalPort && a.Since == b.Since && a.Closed == b.Closed;

        void WriteSymbol(ulong address, FunctionSymbol s)
        {
            _out.Write((byte)Tag.Symbol);
            _out.Write(address);
            Io.WriteSymbol(_out, s);
        }

        void WriteClass((string Module, string Name) key, string? cls)
        {
            _out.Write((byte)Tag.Class);
            _out.Write(key.Module);
            _out.Write(key.Name);
            Io.WriteString(_out, cls);
        }

        void WriteDistinction(DistinctionKey key, string text)
        {
            _out.Write((byte)Tag.SymbolDistinction);
            key.Write(_out);
            _out.Write(text);
        }

        void WriteHandleAnswer((ulong Handle, ulong Tsc) key, (bool Known, OsHandle? Handle) answer)
        {
            _out.Write((byte)Tag.HandleAnswer);
            _out.Write(key.Handle);
            _out.Write(key.Tsc);
            _out.Write(answer.Known);
            _out.Write(answer.Handle != null);
            if (answer.Handle != null)
                Io.WriteHandle(_out, answer.Handle);
        }

        void WriteThreadName(uint id, string? name)
        {
            _out.Write((byte)Tag.ThreadName);
            _out.Write(id);
            Io.WriteString(_out, name);
        }

        public void Dispose()
        {
            _out.Write((byte)Tag.End);
            _out.Dispose(); // the compressed stream, then the file
            _file.Dispose();
        }
    }

    // Reading and writing the recording's parts.
    static class Io
    {
        public static void WriteString(BinaryWriter w, string? s)
        {
            w.Write(s != null);
            if (s != null)
                w.Write(s);
        }

        public static string? ReadString(BinaryReader r) => r.ReadBoolean() ? r.ReadString() : null;

        public static void WriteList(BinaryWriter w, IReadOnlyCollection<ulong> list)
        {
            w.Write(list.Count);
            foreach (ulong x in list)
                w.Write(x);
        }

        public static ulong[] ReadList(BinaryReader r)
        {
            var list = new ulong[r.ReadInt32()];
            for (int i = 0; i < list.Length; i++)
                list[i] = r.ReadUInt64();
            return list;
        }

        public static void WriteEdge(BinaryWriter w, SlotEdge e)
        {
            w.Write(e.Slot);
            w.Write(e.ThreadId);
            w.Write(e.Caller);
            w.Write(e.Callee);
            w.Write(e.Count);
            w.Write(e.Ticks);
            w.Write(e.LastObject);
        }

        public static SlotEdge ReadEdge(BinaryReader r)
        {
            int slot = r.ReadInt32();
            uint thread = r.ReadUInt32();
            var raw = new RawEdge { Caller = r.ReadUInt64(), Callee = r.ReadUInt64(), Count = r.ReadUInt64(), Ticks = r.ReadUInt64(), LastObject = r.ReadUInt64() };
            return new SlotEdge(slot, thread, raw);
        }

        public static void WriteHandle(BinaryWriter w, OsHandle h)
        {
            w.Write(h.Handle);
            w.Write((int)h.Kind);
            w.Write(h.Accepted);
            w.Write(h.LocalPort);
            w.Write(h.Name);
            w.Write(h.Since);
            w.Write(h.Closed);
        }

        public static OsHandle ReadHandle(BinaryReader r) =>
            new OsHandle(r.ReadUInt64(), (HandleKind)r.ReadInt32(), r.ReadBoolean(), r.ReadInt32(), r.ReadString(), r.ReadUInt64(), r.ReadBoolean());

        public static void WriteSymbol(BinaryWriter w, FunctionSymbol s)
        {
            w.Write(s.Address);
            w.Write(s.Module);
            w.Write(s.Name);
            WriteString(w, s.ClassName);
            WriteString(w, s.SourceFile);
            w.Write(s.Resolved);
            w.Write(s.IsInstanceMethod);
            w.Write(s.Offset);
            w.Write(s.SourceLine);
            w.Write(s.ModuleBuiltHere);
            w.Write(s.ModuleStamp);
        }

        public static FunctionSymbol ReadSymbol(BinaryReader r)
        {
            ulong address = r.ReadUInt64();
            string module = r.ReadString(), name = r.ReadString();
            string? cls = ReadString(r), file = ReadString(r);
            bool resolved = r.ReadBoolean(), instance = r.ReadBoolean();
            ulong offset = r.ReadUInt64();
            return new FunctionSymbol(address, module, name, cls, file, resolved, instance, offset)
            {
                SourceLine = r.ReadInt32(),
                ModuleBuiltHere = r.ReadBoolean(),
                ModuleStamp = r.ReadUInt32(),
            };
        }
    }

    /// <summary>Which two functions a distinction is of: each by address, module and build (its time stamp).</summary>
    internal readonly struct DistinctionKey : IEquatable<DistinctionKey>
    {
        readonly ulong _address, _otherAddress;
        readonly string _module, _otherModule;
        readonly uint _stamp, _otherStamp;

        DistinctionKey(ulong address, string module, uint stamp, ulong otherAddress, string otherModule, uint otherStamp)
        {
            _address = address;
            _module = module;
            _stamp = stamp;
            _otherAddress = otherAddress;
            _otherModule = otherModule;
            _otherStamp = otherStamp;
        }

        public static DistinctionKey Of(FunctionSymbol symbol, FunctionSymbol other) =>
            new DistinctionKey(symbol.Address, symbol.Module, symbol.ModuleStamp, other.Address, other.Module, other.ModuleStamp);

        public void Write(BinaryWriter w)
        {
            w.Write(_address);
            w.Write(_module);
            w.Write(_stamp);
            w.Write(_otherAddress);
            w.Write(_otherModule);
            w.Write(_otherStamp);
        }

        public static DistinctionKey Read(BinaryReader r) =>
            new DistinctionKey(r.ReadUInt64(), r.ReadString(), r.ReadUInt32(), r.ReadUInt64(), r.ReadString(), r.ReadUInt32());

        public bool Equals(DistinctionKey o) => _address == o._address && _otherAddress == o._otherAddress && _stamp == o._stamp &&
            _otherStamp == o._otherStamp && string.Equals(_module, o._module, StringComparison.Ordinal) &&
            string.Equals(_otherModule, o._otherModule, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is DistinctionKey o && Equals(o);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = _address.GetHashCode() * 31 + _otherAddress.GetHashCode();
                h = h * 31 + StringComparer.Ordinal.GetHashCode(_module);
                h = h * 31 + StringComparer.Ordinal.GetHashCode(_otherModule);
                return h * 31 + (int)(_stamp ^ _otherStamp);
            }
        }
    }
}
