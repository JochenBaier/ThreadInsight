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
    /// A recording played again: the same model as live, fed the recorded updates up to a moment
    /// (the events of the update it is in up to that moment), its questions answered from the
    /// recording. Forward it goes on from where it is; back, it starts again from the beginning.
    /// </summary>
    public sealed class Replay : ISymbols, IOsState, IDisposable
    {
        sealed class Update
        {
            public long ReadAt;
            public ulong ReadTsc;
            public ulong Time;           // its moment on the tsc (readTsc; after the end: its last event)
            public bool Exited;
            public int RecordDepth;
            public double SnapshotTime;
            public uint SlotsUsed, ActiveThreads, OverflowThreads;
            public ulong Dropped;
            public Dictionary<int, (uint ThreadId, uint Generation)> Slots = new Dictionary<int, (uint, uint)>();
            public List<int> Unavailable = new List<int>();
            public List<SlotEdge> ChangedEdges = new List<SlotEdge>();
            public List<(int, ulong, ulong)> GoneEdges = new List<(int, ulong, ulong)>();
            public List<SlotEvents> Events = new List<SlotEvents>();
            public List<(ulong, ulong)> ChangedModules = new List<(ulong, ulong)>();
            public string? ModuleOrder;
            public ulong[] MutedAdded = Array.Empty<ulong>(), MutedRemoved = Array.Empty<ulong>();
            public Dictionary<ulong, uint> LockOwners = new Dictionary<ulong, uint>();
            public Dictionary<uint, (uint Creator, ulong[] Frames, bool Loading)>? ThreadStarts;
            public List<OsHandle> Handles = new List<OsHandle>();
            public ulong[] Closed = Array.Empty<ulong>();
            public List<(int Slot, (List<SlotEdge> Edges, uint Generation)? Result)> EndedSlots = new List<(int, (List<SlotEdge>, uint)?)>();
            public string? Quiet;
            public ProcessExit? Exit;
        }

        public RecordingHeader Header { get; } = new RecordingHeader();
        readonly List<Update> _updates = new List<Update>();
        // Symbols as the recording went: an address's name changes when a DLL loads again or another one is where it was.
        // Applied with the update they were written before (resolved while the viewer made it); all loaded at once, the
        // last name stood for the whole recording. _firstSymbols: for what is not played (the
        // timeline of the whole recording) and for addresses not reached yet.
        readonly Dictionary<ulong, FunctionSymbol> _symbols = new Dictionary<ulong, FunctionSymbol>();
        readonly Dictionary<ulong, FunctionSymbol> _firstSymbols = new Dictionary<ulong, FunctionSymbol>();
        readonly Dictionary<int, List<(ulong Address, FunctionSymbol Symbol)>> _symbolsFrom = new Dictionary<int, List<(ulong, FunctionSymbol)>>();
        readonly Dictionary<(string, string), string?> _classes = new Dictionary<(string, string), string?>();
        readonly Dictionary<DistinctionKey, string> _distinctions = new Dictionary<DistinctionKey, string>();
        readonly Dictionary<(ulong, ulong), string> _addressDistinctions = new Dictionary<(ulong, ulong), string>(); // older recordings
        readonly Dictionary<(ulong, ulong), (bool, OsHandle?)> _handleAnswers = new Dictionary<(ulong, ulong), (bool, OsHandle?)>();
        readonly Dictionary<ulong, (OsKind Kind, string Name)> _apis = new Dictionary<ulong, (OsKind, string)>();
        readonly Dictionary<uint, string?> _threadNames = new Dictionary<uint, string?>();
        // For stepping: the moments of calls, of OS calls, and of waits that ended (a thread woke up).
        ulong _lastEvent;
        ulong[] _calls = Array.Empty<ulong>(), _osCalls = Array.Empty<ulong>(), _wakeUps = Array.Empty<ulong>();

        /// <summary>The first moment live showed (the first update's): a replay opens there.</summary>
        public ulong FirstShown => _updates.Count > 0 ? _updates[0].Time : Start;

        /// <summary>The first and last moment recorded (tsc).</summary>
        public ulong Start { get; private set; }
        public ulong End { get; private set; }
        public long EventCount { get; private set; }
        public string Path { get; }

        Replay(string path) => Path = path;

        public static Replay Load(string path)
        {
            var replay = new Replay(path);
            using (var file = File.OpenRead(path))
            {
                var head = new BinaryReader(file);
                if (head.ReadString() != RecordingWriter.Magic)
                    throw new InvalidDataException($"{System.IO.Path.GetFileName(path)} is not a ThreadInsight recording.");
                int version = head.ReadInt32();
                if (version != RecordingWriter.Version)
                    throw new InvalidDataException($"{System.IO.Path.GetFileName(path)}: recording version {version}, this viewer reads {RecordingWriter.Version}.");
                using var r = new BinaryReader(new GZipStream(file, CompressionMode.Decompress));
                replay.Read(r);
            }
            replay.Index();
            return replay;
        }

        // The names as recorded, for the model (ThreadNames.Of). Set by the replay shown (UseThreadNames), not by Load: a
        // load runs on a thread of its own and one no longer wanted (another opened meanwhile) took them from the one
        // shown, and its Dispose cleared them.
        Func<uint, string?>? _ownNames;

        /// <summary>This replay's thread names answer ThreadNames.Of (until another's do, or it is disposed).</summary>
        public void UseThreadNames() =>
            ThreadNames.Override = _ownNames ??= id => _threadNames.TryGetValue(id, out var name) ? name : null;

        void Read(BinaryReader r)
        {
            var h = Header;
            h.TscPerSecond = r.ReadDouble();
            h.StartTsc = r.ReadUInt64();
            h.StartFiletime = r.ReadUInt64();
            h.Pid = r.ReadInt32();
            h.ProcessName = r.ReadString();
            h.StartNote = Io.ReadString(r);
            h.MutedMax = r.ReadInt32();
            h.HasOs = r.ReadBoolean();
            h.RecordedAt = DateTime.FromFileTimeUtc(r.ReadInt64()).ToLocalTime();
            while (true)
            {
                int tag;
                try
                {
                    tag = r.ReadByte();
                }
                catch (EndOfStreamException)
                {
                    break; // a recording not closed (the viewer ended): what was written
                }
                try
                {
                    switch ((RecordingWriter.Tag)tag)
                    {
                        case RecordingWriter.Tag.Symbol:
                            ulong address = r.ReadUInt64();
                            var symbol = Io.ReadSymbol(r);
                            if (!_firstSymbols.ContainsKey(address))
                                _firstSymbols[address] = symbol;
                            if (!_symbolsFrom.TryGetValue(_updates.Count, out var from))
                                _symbolsFrom[_updates.Count] = from = new List<(ulong, FunctionSymbol)>();
                            from.Add((address, symbol));
                            break;
                        case RecordingWriter.Tag.Class:
                            string module = r.ReadString(), name = r.ReadString();
                            _classes[(module, name)] = Io.ReadString(r);
                            break;
                        case RecordingWriter.Tag.Distinction:
                            ulong a = r.ReadUInt64(), b = r.ReadUInt64();
                            _addressDistinctions[(a, b)] = r.ReadString();
                            break;
                        case RecordingWriter.Tag.SymbolDistinction:
                            var key = DistinctionKey.Read(r);
                            _distinctions[key] = r.ReadString();
                            break;
                        case RecordingWriter.Tag.HandleAnswer:
                            ulong handle = r.ReadUInt64(), tsc = r.ReadUInt64();
                            bool known = r.ReadBoolean();
                            _handleAnswers[(handle, tsc)] = (known, r.ReadBoolean() ? Io.ReadHandle(r) : null);
                            break;
                        case RecordingWriter.Tag.Api:
                            ulong api = r.ReadUInt64();
                            var kind = (OsKind)r.ReadInt32();
                            _apis[api] = (kind, r.ReadString());
                            break;
                        case RecordingWriter.Tag.ThreadName:
                            uint id = r.ReadUInt32();
                            _threadNames[id] = Io.ReadString(r);
                            break;
                        case RecordingWriter.Tag.Update:
                            _updates.Add(ReadUpdate(r));
                            break;
                        case RecordingWriter.Tag.End:
                            return;
                        default:
                            throw new InvalidDataException($"unknown record {tag}");
                    }
                }
                catch (EndOfStreamException)
                {
                    break; // cut off in the middle of a record: the ones before it
                }
            }
        }

        static Update ReadUpdate(BinaryReader r)
        {
            var u = new Update
            {
                ReadAt = r.ReadInt64(),
                ReadTsc = r.ReadUInt64(),
                Exited = r.ReadBoolean(),
                RecordDepth = r.ReadInt32(),
                SnapshotTime = r.ReadDouble(),
                SlotsUsed = r.ReadUInt32(),
                ActiveThreads = r.ReadUInt32(),
                OverflowThreads = r.ReadUInt32(),
                Dropped = r.ReadUInt64(),
            };
            for (int n = r.ReadInt32(), i = 0; i < n; i++)
                u.Slots[r.ReadInt32()] = (r.ReadUInt32(), r.ReadUInt32());
            for (int n = r.ReadInt32(), i = 0; i < n; i++)
                u.Unavailable.Add(r.ReadInt32());
            for (int n = r.ReadInt32(), i = 0; i < n; i++)
                u.ChangedEdges.Add(Io.ReadEdge(r));
            for (int n = r.ReadInt32(), i = 0; i < n; i++)
                u.GoneEdges.Add((r.ReadInt32(), r.ReadUInt64(), r.ReadUInt64()));
            for (int n = r.ReadInt32(), i = 0; i < n; i++)
            {
                int slot = r.ReadInt32();
                uint thread = r.ReadUInt32(), generation = r.ReadUInt32();
                ulong lost = r.ReadUInt64();
                var events = new RawEvent[r.ReadInt32()];
                for (int e = 0; e < events.Length; e++)
                    events[e] = new RawEvent { Tsc = r.ReadUInt64(), Function = r.ReadUInt64(), Object = r.ReadUInt64(), DepthAndKind = r.ReadUInt64() };
                u.Events.Add(new SlotEvents(slot, thread, events, lost, generation));
            }
            for (int n = r.ReadInt32(), i = 0; i < n; i++)
                u.ChangedModules.Add((r.ReadUInt64(), r.ReadUInt64()));
            if (r.ReadBoolean())
                u.ModuleOrder = r.ReadString();
            u.MutedAdded = Io.ReadList(r);
            u.MutedRemoved = Io.ReadList(r);
            for (int n = r.ReadInt32(), i = 0; i < n; i++)
                u.LockOwners[r.ReadUInt64()] = r.ReadUInt32();
            if (r.ReadBoolean())
            {
                u.ThreadStarts = new Dictionary<uint, (uint, ulong[], bool)>();
                for (int n = r.ReadInt32(), i = 0; i < n; i++)
                {
                    uint id = r.ReadUInt32(), creator = r.ReadUInt32();
                    bool loading = r.ReadBoolean();
                    u.ThreadStarts[id] = (creator, Io.ReadList(r), loading);
                }
            }
            for (int n = r.ReadInt32(), i = 0; i < n; i++)
                u.Handles.Add(Io.ReadHandle(r));
            u.Closed = Io.ReadList(r);
            for (int n = r.ReadInt32(), i = 0; i < n; i++)
            {
                int slot = r.ReadInt32();
                if (!r.ReadBoolean())
                {
                    u.EndedSlots.Add((slot, null));
                    continue;
                }
                uint generation = r.ReadUInt32();
                var edges = new List<SlotEdge>();
                for (int m = r.ReadInt32(), j = 0; j < m; j++)
                    edges.Add(Io.ReadEdge(r));
                u.EndedSlots.Add((slot, (edges, generation)));
            }
            if (r.ReadBoolean())
                u.Quiet = r.ReadString();
            if (r.ReadBoolean())
            {
                bool hasCode = r.ReadBoolean();
                uint code = r.ReadUInt32();
                u.Exit = new ProcessExit(hasCode ? code : (uint?)null, DateTime.FromFileTime(r.ReadInt64()));
            }
            return u;
        }

        // Each update's moment, the range, and the moments to step to.
        void Index()
        {
            ulong last = 0;
            var calls = new List<ulong>();
            var os = new List<ulong>();
            var wakes = new List<ulong>();
            foreach (var u in _updates)
            {
                ulong newest = 0;
                foreach (var slot in u.Events)
                    foreach (var e in slot.Events)
                    {
                        EventCount++;
                        if (e.IsNewThread)
                            continue;
                        newest = Math.Max(newest, e.Tsc);
                        bool api = _apis.TryGetValue(e.Function, out var info);
                        if (!e.IsExit)
                        {
                            calls.Add(e.Tsc);
                            if (api)
                                os.Add(e.Tsc);
                        }
                        else if (api && OsKinds.IsWait(info.Kind))
                            wakes.Add(e.Tsc);
                    }
                u.Time = u.ReadTsc != 0 ? Math.Max(u.ReadTsc, last) : Math.Max(last, newest);
                _lastEvent = Math.Max(_lastEvent, newest);
                last = u.Time;
            }
            calls.Sort();
            os.Sort();
            wakes.Sort();
            _calls = calls.ToArray();
            _osCalls = os.ToArray();
            _wakeUps = wakes.ToArray();
            ulong first = _calls.Length > 0 ? _calls[0] : _updates.Count > 0 ? _updates[0].Time : Header.StartTsc;
            Start = _updates.Count > 0 ? Math.Min(first, _updates[0].Time) : first;
            End = Math.Max(_updates.Count > 0 ? _updates[_updates.Count - 1].Time : Start, _calls.Length > 0 ? _calls[_calls.Length - 1] : Start);
        }

        ThreadTimeline? _timeline;

        /// <summary>The whole recording as one lane per thread (built on first use).</summary>
        public ThreadTimeline Timeline => _timeline ??= ThreadTimeline.Build(_updates.SelectMany(u => u.Events), _apis,
            a => Resolve(a).Name, id => _threadNames.TryGetValue(id, out var n) ? n : null,
            _updates.Any(u => u.Exited) ? _lastEvent : End, Header.TscPerSecond, // exited: its waits ended with it
            _updates.SelectMany(u => u.Slots.Where(s => s.Value.ThreadId == 0).Select(s => (u.Time, s.Key))),
            a => !_apis.ContainsKey(a) && !Info(a).IsLibrary, IsMain, SocketPairs());

        /// <summary>For tests: per update its time (s from the first event), events, and events lost.</summary>
        public IEnumerable<(double Seconds, int Events, ulong Lost)> UpdateLoss() => _updates.Select(u => ((u.Time - Start) / Header.TscPerSecond, u.Events.Sum(e => e.Events.Length), u.Events.Aggregate(0UL, (s, e) => s + e.Lost)));

        /// <summary>For tests: every handle of the recording (its last state).</summary>
        public IEnumerable<OsHandle> AllHandles() => _updates.SelectMany(u => u.Handles).Concat(_handleAnswers.Values.Where(v => v.Item2 != null).Select(v => v.Item2!)).GroupBy(h => h.Handle).Select(g => g.Last());

        // The loopback socket pairs of the whole recording (a handle's last state in it).
        Dictionary<ulong, ulong> SocketPairs()
        {
            var last = new Dictionary<ulong, OsHandle>();
            foreach (var u in _updates)
                foreach (var h in u.Handles)
                    last[h.Handle] = h;
            return LoopbackPairs.Of(last.Values);
        }

        readonly Dictionary<ulong, bool> _isMain = new Dictionary<ulong, bool>();
        // The names as of the moment played (_symbols, _infos, _isMain): a seek changes them on its thread while the window
        // reads them (the lanes' names as they draw).
        readonly object _names = new object();

        // The program's main function (main, wmain, WinMain, wWinMain).
        bool IsMain(ulong address)
        {
            lock (_names)
            {
                if (!_isMain.TryGetValue(address, out bool main))
                {
                    string name = Resolve(address).Name;
                    _isMain[address] = main = !_apis.ContainsKey(address) && (name == "main" || name == "wmain" || name == "WinMain" || name == "wWinMain");
                }
                return main;
            }
        }

        readonly Dictionary<ulong, FunctionInfo> _infos = new Dictionary<ulong, FunctionInfo>();

        /// <summary>A function as the pages name it (its class, whether it is library code).</summary>
        public FunctionInfo Info(ulong address)
        {
            lock (_names)
            {
                if (!_infos.TryGetValue(address, out var info))
                    _infos[address] = info = FunctionInfo.From(Resolve(address), (module, name) => ClassOfFunction(module, name));
                return info;
            }
        }

        /// <summary>A function's name as the pages show it (an OS function: its API name).</summary>
        public string NameOf(ulong address) => _apis.TryGetValue(address, out var api) ? api.Name : Info(address).Display;

        public enum Step { Call, OsCall, WakeUp }

        /// <summary>The next (forward) or previous moment of that kind from a moment; null at the end.</summary>
        public ulong? StepFrom(ulong at, Step kind, bool forward)
        {
            var list = kind == Step.Call ? _calls : kind == Step.OsCall ? _osCalls : _wakeUps;
            // The first one after the moment (forward), or at or after it (back: the one before that is the answer). Back
            // from past the last one ran off the list's end.
            int lo = 0, hi = list.Length;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (forward ? list[mid] <= at : list[mid] < at)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            if (forward)
                return lo < list.Length ? list[lo] : (ulong?)null;
            return lo > 0 ? list[lo - 1] : (ulong?)null;
        }

        /// <summary>A moment (tsc) as the wall clock's time then (local).</summary>
        public DateTime TimeAt(ulong tsc)
        {
            var u = _updates.LastOrDefault(x => x.ReadTsc != 0 && x.ReadTsc <= tsc) ?? _updates.FirstOrDefault(x => x.ReadTsc != 0);
            if (u == null)
                return DateTime.FromFileTimeUtc((long)Header.StartFiletime).ToLocalTime().AddSeconds((tsc - Header.StartTsc) / Header.TscPerSecond);
            double seconds = ((double)tsc - u.ReadTsc) / Header.TscPerSecond;
            return DateTime.FromFileTimeUtc(u.ReadAt).ToLocalTime().AddSeconds(seconds);
        }

        // ---- playing
        LiveModel? _model;
        int _next;          // the next update not applied yet
        ulong _completeTo = 1; // the read of the last update taken whole (Feed)
        int _partial = -1;  // the update whose events are being taken (its state applied), -1: none
        // Events of the partial update fed so far, and the generation of the slot's thread there (after a marker taken in
        // an earlier slice: the marker's; each slice had the batch's first generation, and the story went back to the old
        // thread).
        readonly Dictionary<SlotEvents, (int To, uint Generation)> _taken = new Dictionary<SlotEvents, (int, uint)>();
        ulong _at;
        readonly Dictionary<(int, ulong, ulong), SlotEdge> _edges = new Dictionary<(int, ulong, ulong), SlotEdge>();
        readonly HashSet<ulong> _muted = new HashSet<ulong>();
        readonly Dictionary<ulong, OsHandle> _handles = new Dictionary<ulong, OsHandle>();
        readonly Dictionary<int, (List<SlotEdge>, uint)?> _ended = new Dictionary<int, (List<SlotEdge>, uint)?>();
        Dictionary<ulong, uint> _lockOwners = new Dictionary<ulong, uint>();
        Dictionary<uint, (uint Creator, ulong[] Frames, bool Loading)> _starts = new Dictionary<uint, (uint, ulong[], bool)>();
        List<(ulong, ulong)> _changedModules = new List<(ulong, ulong)>();
        List<string> _moduleOrder = new List<string>();
        IReadOnlyList<string> _quiet = Array.Empty<string>();
        Update? _state; // the update whose state is applied last

        /// <summary>The moment shown last.</summary>
        public ulong At => _at;

        /// <summary>The exit, once the replay is past it.</summary>
        public ProcessExit? Exit { get; private set; }

        /// <summary>The last ShowAt was stopped before its moment (At: where it got to).</summary>
        public bool Stopped { get; private set; }

        /// <summary>How many recorded updates ShowAt(tsc) feeds whole from where the replay is (all before it after a step back).</summary>
        public int UpdatesOnTheWay(ulong tsc)
        {
            int to = 0;
            while (to < _updates.Count && _updates[to].Time <= tsc)
                to++;
            int from = _model == null || tsc < _at ? 0 : _next;
            return Math.Max(0, to - from);
        }

        /// <summary>
        /// The model's state at a moment (tsc): what the pages show. passed: each update on the way
        /// there (a page that builds on what it was shown before, as live: the parallel stacks' places).
        /// </summary>
        public ModelSnapshot ShowAt(ulong tsc, Action<ModelSnapshot, ulong>? passed = null) => ShowAt(tsc, passed, null)!;

        /// <summary>
        /// As ShowAt, on a thread of its own (the window's seek; the window reads names meanwhile: Resolve, Info, NameOf are
        /// locked). stop: asked before each update on the way; true: it stops there, at the last update fed (At is its
        /// moment; Stopped), and returns its snapshot (null: none fed in this call). A long jump fed thousands of updates
        /// on the window's thread: 38.7 s without input to 600 s of a recording.
        /// </summary>
        public ModelSnapshot? ShowAt(ulong tsc, Action<ModelSnapshot, ulong>? passed, Func<bool>? stop)
        {
            Stopped = false;
            if (_model == null || tsc < _at)
                Restart();
            ulong before = _at;
            _at = tsc;
            // The updates before the moment one by one, as live (each its events, read at its moment:
            // fed all at once, the model saw another program: a start's thread kinds named by the
            // wrong function); the update the moment is in up to the moment.
            ModelSnapshot? shown = null;
            ulong shownAt = 0;
            bool atUpdate = false;
            while (true)
            {
                int index = _partial >= 0 ? _partial : _next;
                if (index >= _updates.Count)
                    break;
                var u = _updates[index];
                if (_partial < 0)
                {
                    if (stop != null && stop())
                    {
                        Stopped = true;
                        _at = shown != null ? shownAt : before; // where the state is
                        return shown;
                    }
                    // Not entered at the moment of the update applied last (what live showed then: events of before it that
                    // the next one read late were not known yet; 15 of 100 moments differed), nor
                    // while none of its events are due: its state (its symbols too) is of later.
                    // A moment past the last update is in the next one: all its events up to the moment, late ones too.
                    if (_state != null && u.Time > tsc &&
                        (tsc <= _state.Time || !u.Events.Any(s => s.Events.Length > 0 && s.Events[0].Tsc <= tsc)))
                        break;
                    Apply(u, index);
                    _partial = index;
                }
                bool whole = u.Time <= tsc;
                var events = Take(u, whole, tsc);
                if (!whole)
                {
                    if (events.Count > 0 || shown == null)
                        shown = Feed(events, tsc, false, whole: false);
                    atUpdate = false;
                    break;
                }
                _taken.Clear();
                _partial = -1;
                _next = index + 1;
                if (shown != null)
                    passed?.Invoke(shown, shownAt);
                shown = Feed(events, u.ReadTsc, u.Exited, whole: true, u.ReadAt);
                _completeTo = Math.Max(_completeTo, u.ReadTsc);
                shownAt = u.Time;
                atUpdate = true;
            }
            // Past the last update (or right after one): the waits count to the moment.
            if (shown == null || atUpdate && _state != null && !_state.Exited && tsc > _state.Time)
            {
                if (shown != null)
                    passed?.Invoke(shown, shownAt);
                shown = Feed(new List<SlotEvents>(), tsc, _state?.Exited == true, whole: false);
            }
            return shown;
        }

        // An update's events from the last taken on: all of them, or up to the moment.
        List<SlotEvents> Take(Update u, bool whole, ulong tsc)
        {
            var events = new List<SlotEvents>();
            for (int k = 0; k < u.Events.Count; k++)
            {
                var slot = u.Events[k];
                var (from, generation) = _taken.TryGetValue(slot, out var taken) ? taken : (0, slot.Generation);
                if (slot.Events.Length == 0)
                {
                    // A read of lost events only: at its place among the slot's reads, before the next one's first event.
                    // Taken with the update's end, it came after the events read after it, and its gap cleared the stack
                    // they had built (a stop at an update's last event, then its moment).
                    if (from > 0 || slot.Lost == 0)
                        continue;
                    var next = u.Events.Skip(k + 1).FirstOrDefault(n => n.Slot == slot.Slot && n.Events.Length > 0);
                    if (!whole && !(next != null && next.Events[0].Tsc <= tsc))
                        continue;
                    events.Add(new SlotEvents(slot.Slot, slot.ThreadId, Array.Empty<RawEvent>(), slot.Lost, generation));
                    _taken[slot] = (1, generation);
                    continue;
                }
                int to = from;
                while (to < slot.Events.Length && (whole || slot.Events[to].Tsc <= tsc))
                    to++;
                if (to == from)
                    continue;
                var part = new RawEvent[to - from];
                Array.Copy(slot.Events, from, part, 0, part.Length); // copied: the model changes them
                events.Add(new SlotEvents(slot.Slot, slot.ThreadId, part, from == 0 ? slot.Lost : 0, generation));
                int marker = Array.FindLastIndex(part, e => e.IsNewThread);
                _taken[slot] = (to, marker >= 0 ? (uint)part[marker].Object : generation);
            }
            return events;
        }

        // The model given events, read at a moment (readAt: the recorded one; 0: from the moment). whole: a recorded update's
        // events, all of them (as live: the muted calls are shared out then).
        ModelSnapshot Feed(List<SlotEvents> events, ulong tsc, bool exited, bool whole, long readAt = 0)
        {
            var state = _state ?? _updates.FirstOrDefault();
            if (exited && state != null)
            {
                readAt = state.ReadAt;
                tsc = 0;
            }
            else if (readAt == 0 || tsc == 0)
                readAt = DateTime.SpecifyKind(TimeAt(tsc), DateTimeKind.Local).ToUniversalTime().ToFileTimeUtc();
            double time = state == null ? 0 : state.SnapshotTime + (state.ReadTsc != 0 && tsc > state.ReadTsc ? (tsc - state.ReadTsc) / Header.TscPerSecond : 0);
            var snapshot = new BlockSnapshot(time, state?.SlotsUsed ?? 0, state?.ActiveThreads ?? 0, state?.OverflowThreads ?? 0, state?.Dropped ?? 0,
                _edges.Values.ToList(), new Dictionary<int, (uint, uint)>(state?.Slots ?? new Dictionary<int, (uint, uint)>()), state?.Unavailable ?? new List<int>());
            _model!.RecordDepth = state?.RecordDepth ?? int.MaxValue;
            _model.SharesMutedCalls = whole;
            // The waits' wakers, as live: all rings were read again after the update before (its events are all there are
            // before its read). After the last update nothing comes any more.
            bool last = _partial < 0 && _next >= _updates.Count;
            var update = _model.Update(snapshot, this, exited, events, readAt, tsc, last ? ulong.MaxValue : _completeTo);
            // All recorded updates taken (not at the program's exit: updates after it still had events, and a recording
            // stopped before the program ended never got there): events still held for their
            // thread's kind are counted, as LiveSession does at the end.
            if (_partial < 0 && _next >= _updates.Count && _model.HeldEvents > 0)
            {
                _model.FinishHeld();
                update = _model.Update(snapshot, this, exited, new List<SlotEvents>(), readAt, tsc, ulong.MaxValue);
            }
            update.QuietThreads = _quiet;
            if (exited)
                Exit ??= _updates.Select(x => x.Exit).LastOrDefault(x => x != null) ?? new ProcessExit(null, DateTime.FromFileTimeUtc(state!.ReadAt).ToLocalTime());
            return update;
        }

        void Restart()
        {
            _model = new LiveModel(Header.TscPerSecond, Header.StartTsc, Header.StartFiletime) { StartNote = Header.StartNote };
            _model.Os = Header.HasOs ? this : null;
            _model.EndedSlot = s => _ended.TryGetValue(s, out var e) ? e : null;
            _model.EndedSlotEdges = s => _ended.TryGetValue(s, out var e) && e is var (edges, _) ? edges : new List<SlotEdge>();
            _next = 0;
            _partial = -1;
            _completeTo = 1; // the first update's waits: with the second one's events
            _taken.Clear();
            _edges.Clear();
            _muted.Clear();
            _handles.Clear();
            _ended.Clear();
            _lockOwners = new Dictionary<ulong, uint>();
            _starts = new Dictionary<uint, (uint, ulong[], bool)>();
            _changedModules = new List<(ulong, ulong)>();
            _moduleOrder = new List<string>();
            _quiet = Array.Empty<string>();
            _state = null;
            _at = 0;
            Exit = null;
            lock (_names)
            {
                _symbols.Clear();
                _infos.Clear();
                _isMain.Clear();
            }
        }

        // An update's state (index: its place): its edges, OS block, symbols and answers that change with time.
        void Apply(Update u, int index)
        {
            if (_symbolsFrom.TryGetValue(index, out var symbols))
                lock (_names)
                    foreach (var (address, symbol) in symbols)
                    {
                        _symbols[address] = symbol;
                        _infos.Remove(address);
                        _isMain.Remove(address);
                    }
            foreach (var k in u.GoneEdges)
                _edges.Remove(k);
            foreach (var e in u.ChangedEdges)
                _edges[(e.Slot, e.Caller, e.Callee)] = e;
            _changedModules.AddRange(u.ChangedModules);
            if (u.ModuleOrder != null)
                _moduleOrder = u.ModuleOrder.Length == 0 ? new List<string>() : u.ModuleOrder.Split('\n').ToList();
            foreach (ulong m in u.MutedRemoved)
                _muted.Remove(m);
            foreach (ulong m in u.MutedAdded)
                _muted.Add(m);
            _lockOwners = u.LockOwners;
            if (u.ThreadStarts != null)
                _starts = u.ThreadStarts;
            foreach (var h in u.Handles)
                _handles[h.Handle] = h;
            foreach (ulong c in u.Closed)
                _handles.Remove(c);
            foreach (var (slot, result) in u.EndedSlots)
                _ended[slot] = result;
            if (u.Quiet != null)
                _quiet = u.Quiet.Length == 0 ? Array.Empty<string>() : u.Quiet.Split('\n');
            _state = u;
        }

        // ---- ISymbols: the recorded answers
        public FunctionSymbol Resolve(ulong address)
        {
            lock (_names)
                return _symbols.TryGetValue(address, out var s) || _firstSymbols.TryGetValue(address, out s) ? s
                    : new FunctionSymbol(address, "?", $"0x{address:X}", null, null, false);
        }

        public IReadOnlyList<(ulong Base, ulong End)> TakeChangedModules()
        {
            var changed = _changedModules;
            _changedModules = new List<(ulong, ulong)>();
            return changed;
        }

        public IReadOnlyList<string> ModuleOrder => _moduleOrder;
        public string? ClassOfFunction(string module, string name) => _classes.TryGetValue((module, name), out var c) ? c : null;
        public string Distinction(FunctionSymbol symbol, FunctionSymbol other) =>
            _distinctions.TryGetValue(DistinctionKey.Of(symbol, other), out var d) ? d
            : _addressDistinctions.TryGetValue((symbol.Address, other.Address), out d) ? d : $" [+0x{symbol.Offset:X}]";

        // ---- IOsState: the recorded state at the moment shown
        public IReadOnlyDictionary<ulong, (OsKind Kind, string Name)> Apis => _apis;
        public IReadOnlyDictionary<ulong, OsHandle> Handles => _handles;
        public (bool Known, OsHandle? Handle) HandleAt(ulong handle, ulong tsc) => _handleAnswers.TryGetValue((handle, tsc), out var a) ? a : (false, null);
        public bool IsMuted(ulong function) => _muted.Contains(function);
        public bool IsSignal(ulong api) => false; // (what to mute is decided live)
        public int MutedCount => _muted.Count;
        public int MutedMax => Header.MutedMax;
        // As recorded, taken as read at the update's moment (when they were read is not in a recording).
        public LockOwners ReadLockOwners(IReadOnlyCollection<ulong> sections) =>
            new LockOwners(new Dictionary<ulong, uint>(_lockOwners), _state?.ReadTsc ?? 0, _state?.ReadTsc ?? 0);
        public IReadOnlyDictionary<uint, (uint Creator, ulong[] Frames, bool Loading)> ReadThreadStarts() => _starts;

        public void Dispose()
        {
            if (_ownNames != null && ThreadNames.Override == _ownNames)
                ThreadNames.Override = null; // only its own: not those of the replay shown now
        }
    }
}
