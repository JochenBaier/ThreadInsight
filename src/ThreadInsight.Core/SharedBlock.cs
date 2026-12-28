// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace ThreadInsight.Core
{
    /// <summary>Layout of the shared memory block written by ThreadInsightRuntime.dll (mirrors lv_shared.h).</summary>
    public static class BlockLayout
    {
        public const uint Magic = 0x3157564C; // "LVW1"
        public const uint Version = 6;      // 4: ThreadSlot.pairs, the table filled in order (3 is read too: its tables whole); 5: the hooks sleep until a viewer holds WakeEvent (layout as 4); 6: WaitEnd.AllAbandoned (layout as 4)
        public const uint OldestVersion = 3;

        /// <summary>
        /// The event a viewer holds while it wants a program (runtime 5 on): its hooks sleep without one
        /// (only return, about 3 ns a call), and wake up within 200 ms of it (they sleep again when it is gone).
        /// </summary>
        public static string WakeEvent(int pid) => $@"Local\ThreadInsight_{pid}_viewer";
        public const int HeaderSize = 64;
        public const int SlotHeaderSize = 64;
        public const int EdgeSize = 40;
        public const int EventSize = 32;

        public const int VersionOffset = 4, MaxThreads = 12, TableSize = 16, ThreadCount = 20, TscPerSecond = 24, OverflowThreads = 32,
            ActiveThreads = 36, RecordEvents = 40, EventRingSize = 44, StartTsc = 48, StartFiletime = 56;
        public const int SlotThreadId = 0, SlotGeneration = 4, SlotDropped = 8, SlotEventsWritten = 16, SlotPairs = 24, SlotTaking = 28, SlotGenerationStart = 32;
        public const int SlotEventsFailed = 40; // events the runtime could not write (no memory for its ring): lost too
        public const int SlotEventsFailedAt = 48; // ... where: 128 bits, bit n: before the event at position n * RingCommitEvents (0: an older runtime)
        public const int RingCommitEvents = 2048;

        public static bool Readable(uint version) => version >= OldestVersion && version <= Version;

        public static string MappingName(int pid) => $"Local\\ThreadInsight_{pid}";
        public static string EventsMappingName(int pid) => $"Local\\ThreadInsight_{pid}_events";
    }

    /// <summary>One call event from a thread's ring (mirrors lv::Event).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct RawEvent
    {
        public ulong Tsc;
        public ulong Function;
        /// <summary>The call's object, also in its exit; a wait for one of several objects that one of them ended: that one.</summary>
        public ulong Object;
        public ulong DepthAndKind;

        public const ulong ExitFailed = 1UL << 63;

        const int WaitEndShift = 48;

        public int Depth => (int)((DepthAndKind & 0xFFFF_FFFF) >> 1);
        /// <summary>An exit of a wait: how it ended (lv::WaitResult); NotKnown: not a wait, or an older runtime.</summary>
        public WaitEnd WaitEnd => (WaitEnd)((DepthAndKind >> WaitEndShift) & 15);
        /// <summary>Not an exit: another object of the wait above it, which waits for all of several.</summary>
        public bool IsWaitedObject => WaitEnd == WaitEnd.WaitedObject && IsExit;
        public bool IsExit => (DepthAndKind & 1) != 0;
        /// <summary>An exit of a signal that failed (lv::kExitFailed): no wait was ended by it. For SignalObjectAndWait the
        /// signal part recorded before it.</summary>
        public bool Failed => (DepthAndKind & ExitFailed) != 0;
        /// <summary>Not a call: a new thread took the slot here (runtime layout 4; Object: the slot's generation).</summary>
        public bool IsNewThread => Function == 0;
    }

    /// <summary>How a wait ended, as its call returned it (lv::WaitResult).</summary>
    public enum WaitEnd : byte
    {
        NotKnown,
        Signalled, // its object, or the one in RawEvent.Object
        TimedOut,
        Apc,       // APCs or completion routines ran in it
        Failed,
        Abandoned, // a mutex whose owner ended without releasing it
        All,       // all of several objects: the last one signalled ended it
        Input,     // messages or input
        WaitedObject, // see RawEvent.IsWaitedObject
        AllAbandoned, // all of several objects, a mutex among them abandoned: all of them its (an older runtime does not say it)
    }

    /// <summary>New events of one thread slot since the last read.</summary>
    public sealed class SlotEvents
    {
        public SlotEvents(int slot, uint threadId, RawEvent[] events, ulong lost, uint generation = 0, uint? threadGeneration = null)
        {
            Slot = slot;
            ThreadId = threadId;
            Events = events;
            Lost = lost;
            Generation = generation;
            int marker = threadGeneration == null ? Array.FindLastIndex(events, e => e.IsNewThread) : -1;
            ThreadGeneration = threadGeneration ?? (marker >= 0 ? (uint)events[marker].Object : generation);
        }

        public int Slot { get; }
        /// <summary>The generation at the start of this batch; markers advance it within the batch.
        /// 0: a legacy runtime; UnknownGeneration: the owner of the prefix is not known.</summary>
        public uint Generation { get; }
        /// <summary>The slot's thread when it was read, and its generation: not an older thread's whose events are in here too.</summary>
        public uint ThreadId { get; }
        public uint ThreadGeneration { get; }
        public RawEvent[] Events { get; }
        public ulong Lost { get; } // events overwritten before they could be read (gap before Events)
        /// <summary>A gap before Events whose loss is counted already (held events given again, StoryBuilder).</summary>
        internal bool GapBefore { get; set; }
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RawEdge
    {
        public ulong Callee;
        public ulong Caller;
        public ulong Count;
        public ulong Ticks;
        public ulong LastObject; // rcx of the last call: `this` for member functions
    }

    /// <summary>One caller -> callee pair as counted by one thread slot.</summary>
    public readonly struct SlotEdge
    {
        /// <summary>The same pair under other function addresses (see LiveModel: a reloaded module).</summary>
        public SlotEdge With(ulong caller, ulong callee, ulong count, ulong ticks) =>
            new SlotEdge(Slot, ThreadId, new RawEdge { Caller = caller, Callee = callee, Count = count, Ticks = ticks, LastObject = LastObject });

        public SlotEdge(int slot, uint threadId, in RawEdge e)
        {
            Slot = slot;
            ThreadId = threadId;
            Caller = e.Caller;
            Callee = e.Callee;
            Count = e.Count;
            Ticks = e.Ticks;
            LastObject = e.LastObject;
        }

        public int Slot { get; }
        public uint ThreadId { get; }
        public ulong Caller { get; }
        public ulong Callee { get; }
        public ulong Count { get; }
        public ulong Ticks { get; }
        public ulong LastObject { get; }
    }

    public sealed class BlockSnapshot
    {
        public BlockSnapshot(double time, uint slotsUsed, uint activeThreads, uint overflowThreads, ulong dropped, List<SlotEdge> edges,
            Dictionary<int, (uint ThreadId, uint Generation)>? slots = null, IReadOnlyCollection<int>? unavailableSlots = null)
        {
            Slots = slots ?? new Dictionary<int, (uint, uint)>();
            UnavailableSlots = unavailableSlots ?? Array.Empty<int>();
            Time = time;
            SlotsUsed = slotsUsed;
            ActiveThreads = activeThreads;
            OverflowThreads = overflowThreads;
            Dropped = dropped;
            Edges = edges;
        }

        /// <summary>The same snapshot with other edges.</summary>
        public BlockSnapshot WithEdges(List<SlotEdge> edges) =>
            new BlockSnapshot(Time, SlotsUsed, ActiveThreads, OverflowThreads, Dropped, edges, Slots as Dictionary<int, (uint, uint)>, UnavailableSlots);

        public double Time { get; }
        public uint SlotsUsed { get; }
        public uint ActiveThreads { get; }
        public uint OverflowThreads { get; }
        public ulong Dropped { get; }
        public List<SlotEdge> Edges { get; }

        /// <summary>
        /// Per slot: its thread (0: it ended, the slot is free) and how many threads had it so far
        /// (a new one has a new generation; 0 with a runtime that does not count them).
        /// </summary>
        public IReadOnlyDictionary<int, (uint ThreadId, uint Generation)> Slots { get; }
        /// <summary>Slots whose identity or table changed during this read. They are neither live nor
        /// ended observations; keep cached totals, but do not present their old stacks as current.</summary>
        public IReadOnlyCollection<int> UnavailableSlots { get; }
    }

    /// <summary>Read-only view of a process's "Local\ThreadInsight_&lt;pid&gt;" block.</summary>
    public sealed class SharedBlock : IDisposable
    {
        readonly MemoryMappedFile _file;
        readonly RawView _view; // the slots and their tables, not committed by the viewer (RawView)
        RawEdge[]? _table; // Read's buffer (EdgeRoom)
        readonly long _slotSize;
        readonly Stopwatch _clock = Stopwatch.StartNew();

        SharedBlock(int pid, MemoryMappedFile file, RawView view)
        {
            Pid = pid;
            _file = file;
            _view = view;
            MaxThreads = (int)view.ReadUInt32(BlockLayout.MaxThreads);
            TableSize = (int)view.ReadUInt32(BlockLayout.TableSize);
            TscPerSecond = view.ReadUInt64(BlockLayout.TscPerSecond);
            _slotSize = BlockLayout.SlotHeaderSize + (long)TableSize * BlockLayout.EdgeSize;
            _pairsInOrder = view.ReadUInt32(BlockLayout.VersionOffset) >= 4;
            _threadOf = new ulong[MaxThreads];
        }

        // The runtime fills its pair tables in order (layout 4): only table[0, pairs) is copied.
        readonly bool _pairsInOrder;

        public int Pid { get; }
        public int MaxThreads { get; }
        public int TableSize { get; }
        public double TscPerSecond { get; }
        public ulong StartTsc => _view.ReadUInt64(BlockLayout.StartTsc);
        public ulong StartFiletime => _view.ReadUInt64(BlockLayout.StartFiletime);

        // Event recording: the flag in the header is the only thing the reader writes.
        MemoryMappedFile? _writable;
        MemoryMappedViewAccessor? _header;
        MemoryMappedFile? _eventsFile;
        RawView? _events; // the rings (34 GB reserved): only what the threads wrote is committed
        readonly Dictionary<int, ulong> _eventsRead = new Dictionary<int, ulong>();
        readonly Dictionary<int, ulong> _failedSeen = new Dictionary<int, ulong>(); // per slot: how many of its events_failed were reported
        readonly Dictionary<int, (ulong Low, ulong High)> _failedAtSeen = new Dictionary<int, (ulong, ulong)>(); // ... and at which places
        int _nextReadSlot; // the slot the next read starts at (one a read with a budget did not take whole)
        /// <summary>How far each slot's ring has been read (events), for the runtime: its holding at the start, its muting
        /// when a ring is far from read.</summary>
        public IEnumerable<KeyValuePair<int, ulong>> EventsRead => _eventsRead;
        /// <summary>Events per thread ring.</summary>
        /// <summary>The slots used so far: more when a new thread came (one that takes an ended thread's slot does not count).</summary>
        public uint SlotsUsed => _view.ReadUInt32(BlockLayout.ThreadCount);
        public uint RingSize => _view.ReadUInt32(BlockLayout.EventRingSize);
        bool _readBefore; // recording was switched on before by this reader (then not from the rings' beginning again)

        /// <summary>The event a viewer holds while it waits for the next program (lv::kWaitingViewerEvent).</summary>
        public const string WaitingViewerEvent = @"Local\ThreadInsight_WaitingViewer";
        /// <summary>
        /// A viewer that follows (--follow) holds this event (manual reset). Set by the one who starts the next program (the VS
        /// extension): the viewer waits for it whatever it shows, any program, and resets the event once it does.
        /// </summary>
        public static string NextProgramEvent(int viewer) => $@"Local\ThreadInsight_Viewer_{viewer}_Next";

        /// <summary>
        /// A program that started for a waiting viewer waits at its first call until the viewer reads
        /// its rings (lv::kWaitForViewerMs at most): let it go on. Only for ProgramClaim: the program may be another
        /// viewer's.
        /// </summary>
        internal static void LetGoOn(int pid) => AtStart(pid, reading => reading.Set());

        /// <summary>The program waits at its first call for a viewer, and has not been told to go on.</summary>
        public static bool WaitsForViewer(int pid) => StandsAtStart(pid) == true;

        /// <summary>The same; null: not known, its event can't be opened. This viewer can't let it go on then: one that runs
        /// as administrator, if it lets others read only (all else looked as usual, and the program stood for 30 s).</summary>
        internal static bool? StandsAtStart(int pid)
        {
            bool told = false;
            return AtStart(pid, reading => told = reading.WaitOne(0)) is bool there ? there && !told : (bool?)null;
        }

        // False: no such event (the program keeps it only while it waits); null: it can't be opened.
        static bool? AtStart(int pid, Action<System.Threading.EventWaitHandle> then)
        {
            try
            {
                if (!System.Threading.EventWaitHandle.TryOpenExisting($@"Local\ThreadInsight_{pid}_reading", out var reading))
                    return false;
                using (reading)
                    then(reading);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>The program records events now (since its start, when a viewer waited for it).</summary>
        public bool Recording => _view.ReadUInt32(BlockLayout.RecordEvents) != 0;

        /// <summary>Changes the depth down to which calls are recorded, while recording is on.</summary>
        /// <summary>The depth the runtime records events to now (0: not recording).</summary>
        public uint RecordingDepth => _view.ReadUInt32(BlockLayout.RecordEvents);
        public void SetRecordingDepth(uint depth) => _header?.Write(BlockLayout.RecordEvents, Math.Max(1u, depth));

        /// <summary>Switches event recording in the program on (calls down to `depth`) or off. False if not possible.</summary>
        public bool SetRecording(bool on, uint depth = 16)
        {
            try
            {
                if (_header == null)
                {
                    _writable = MemoryMappedFile.OpenExisting(BlockLayout.MappingName(Pid), MemoryMappedFileRights.ReadWrite);
                    _header = _writable.CreateViewAccessor(0, BlockLayout.HeaderSize, MemoryMappedFileAccess.ReadWrite);
                }
                if (on && _events == null)
                {
                    _eventsFile = MemoryMappedFile.OpenExisting(BlockLayout.EventsMappingName(Pid), MemoryMappedFileRights.Read);
                    // Its full size: the rings are only reserved until their threads record (see TryOpen).
                    long size = (long)MaxThreads * _view.ReadUInt32(BlockLayout.EventRingSize) * BlockLayout.EventSize;
                    _events = RawView.Map(_eventsFile.SafeMemoryMappedFileHandle, size, write: false);
                }
                if (on)
                {
                    // Start reading at what has been written so far; a program that records since
                    // its start (a viewer waited for it): from the rings' beginning, so its start is in.
                    bool fromStart = _header.ReadUInt32(BlockLayout.RecordEvents) != 0 && _eventsRead.Count == 0 && !_readBefore;
                    _readBefore = true;
                    ulong ring = _view.ReadUInt32(BlockLayout.EventRingSize);
                    _eventsRead.Clear();
                    _readGeneration.Clear(); // the positions start again: so do their generations
                    uint slots = Math.Min(_view.ReadUInt32(BlockLayout.ThreadCount), (uint)MaxThreads);
                    for (int s = 0; s < slots; s++)
                    {
                        if (!_view.IsCommitted(SlotOffset(s), BlockLayout.SlotHeaderSize))
                            continue; // not set up yet: from its beginning when it is
                        ulong written = _view.ReadUInt64(SlotOffset(s) + BlockLayout.SlotEventsWritten);
                        // From the beginning: what was overwritten before this first read counts as lost
                        // (before, it was left out silently: a start that was not there, 0 events lost).
                        _eventsRead[s] = fromStart ? 0 : written;
                        // Nor are the events that could not be written before this its losses: the
                        // count first, each place is set before it is counted.
                        if (!fromStart)
                        {
                            _failedSeen[s] = _view.ReadUInt64(SlotOffset(s) + BlockLayout.SlotEventsFailed);
                            _failedAtSeen[s] = FailedAt(SlotOffset(s));
                        }
                    }
                }
                // The flag and its owner together (apart, an old block closed in between switched the new one's
                // recording off). Off only by its owner (or with none).
                lock (s_recordingOwner)
                {
                    if (on)
                    {
                        _header.Write(BlockLayout.RecordEvents, Math.Max(1u, depth));
                        s_recordingOwner[Pid] = this;
                    }
                    else if (!s_recordingOwner.TryGetValue(Pid, out var last) || ReferenceEquals(last, this))
                    {
                        _header.Write(BlockLayout.RecordEvents, 0u);
                        s_recordingOwner.Remove(Pid);
                    }
                }
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        long SlotOffset(int slot) => BlockLayout.HeaderSize + slot * _slotSize;

        /// <summary>Events written since the last call, per thread slot, in order.</summary>
        readonly Dictionary<int, uint> _readGeneration = new Dictionary<int, uint>(); // per slot: whose events come next

        /// <summary>
        /// A slot's thread, generation and where the generation's events begin, read whole: not while a
        /// new thread takes the slot (taking: its table cleared, its thread, start and generation set),
        /// the generation the same before and after. Null when that did not succeed in a few tries.
        /// </summary>
        (uint ThreadId, uint Generation, ulong Start)? ReadSlotHeader(long slotOffset)
        {
            // The runtime counts a slot (thread_count), then commits it: not readable for a moment.
            if (!_view.IsCommitted(slotOffset, BlockLayout.SlotHeaderSize))
                return null;
            for (int tries = 0; tries < 8; tries++)
            {
                if (tries > 0)
                    Thread.Yield();
                if (_view.ReadUInt32(slotOffset + BlockLayout.SlotTaking) != 0)
                    continue;
                uint generation = _view.ReadUInt32(slotOffset + BlockLayout.SlotGeneration);
                uint threadId = _view.ReadUInt32(slotOffset + BlockLayout.SlotThreadId);
                ulong start = _view.ReadUInt64(slotOffset + BlockLayout.SlotGenerationStart);
                if (_view.ReadUInt32(slotOffset + BlockLayout.SlotTaking) == 0 && _view.ReadUInt32(slotOffset + BlockLayout.SlotGeneration) == generation)
                {
                    if (threadId != 0)
                        Volatile.Write(ref _threadOf[(slotOffset - BlockLayout.HeaderSize) / _slotSize], (ulong)generation << 32 | threadId);
                    return (threadId, generation, start);
                }
            }
            return null;
        }
        // Per slot: the last thread seen running in it, by its generation (upper half). At its end the runtime sets the thread's id
        // in the slot to 0. (Read by the drainer and by the updates.)
        readonly ulong[] _threadOf;
        uint ThreadOf(int slot, uint generation) => Volatile.Read(ref _threadOf[slot]) is ulong seen && seen >> 32 == generation ? (uint)seen : 0;
        /// <summary>Events of a thread whose generation is not known (left out).</summary>
        public const uint UnknownGeneration = uint.MaxValue;

        // budget: at most this many events (what a slot has beyond it stays in its ring for the next read). The reader's
        // queue checked its room before a read of all rings, and took the whole read: it went far past its limit.
        // The next read starts at the slot that was not read whole, so all slots get their turn.
        public List<SlotEvents> ReadEvents(long budget = long.MaxValue)
        {
            var result = new List<SlotEvents>();
            LeftUnread = false;
            if (_events == null)
                return result;
            ulong started = Tsc.Now ?? 0; // before the rings' ends are read: what was written before it is in them
            ulong ringSize = _view.ReadUInt32(BlockLayout.EventRingSize);
            uint slots = Math.Min(_view.ReadUInt32(BlockLayout.ThreadCount), (uint)MaxThreads);
            void ReadTo(int slot, ulong tsc) => _readTo[slot] = Math.Max(_readTo.TryGetValue(slot, out ulong had) ? had : 0, tsc);
            void Complete()
            {
                ulong to = started, all = started;
                for (int s = 0; s < slots; s++)
                {
                    // Not read this time: complete up to the last read of it, or up to now if nothing in it is unread.
                    if (!(_readTo.TryGetValue(s, out ulong read) && read >= started) && !Unread(s))
                        ReadTo(s, read = started);
                    all = Math.Min(all, read);
                    // One that can't be read for long (its thread was ended while it took the slot) does not hold up the others.
                    if (!_unreadableSince.TryGetValue(s, out ulong since) || started - Math.Min(started, since) < UnreadableSeconds * TscPerSecond)
                        to = Math.Min(to, read);
                }
                // At least 1: known, though nothing is complete while a ring was never read (0 is "not known").
                if (started != 0)
                {
                    CompleteTo = Math.Max(Math.Max(CompleteTo, 1), to);
                    AllReadTo = Math.Max(Math.Max(AllReadTo, 1), all);
                }
            }
            if (budget <= 0)
            {
                for (int s = 0; s < slots && !LeftUnread; s++)
                    LeftUnread = Unread(s);
                Complete();
                return result;
            }
            int startAt = slots > 0 ? (int)(_nextReadSlot % slots) : 0;
            _nextReadSlot = 0;
            bool cut = false; // a slot not read whole: the next read starts with it
            for (int k = 0; k < slots; k++)
            {
                int s = (startAt + k) % (int)slots;
                if (budget <= 0)
                {
                    if (!cut)
                        _nextReadSlot = s;
                    for (; k < slots && !LeftUnread; k++)
                        LeftUnread = Unread((startAt + k) % (int)slots);
                    break;
                }
                long slotOffset = SlotOffset(s);
                if (!_view.IsCommitted(slotOffset, BlockLayout.SlotHeaderSize))
                    continue; // not set up yet
                ulong written = _view.ReadUInt64(slotOffset + BlockLayout.SlotEventsWritten);
                _eventsRead.TryGetValue(s, out ulong read);
                // Events the runtime could not write (no memory for the ring's next pages): lost too, but not a gap in
                // the ring (the reading position and whose the events are stay as they are). Also when nothing could be
                // written since: their count alone.
                // Taken as counted only with a batch that says it (a read not taken, its slot being taken: counted next
                // time; it was noted before, and the next read said 0).
                ulong failed = _view.ReadUInt64(slotOffset + BlockLayout.SlotEventsFailed);
                _failedSeen.TryGetValue(s, out ulong failedBefore);
                ulong notWritten = failed > failedBefore ? failed - failedBefore : 0;
                // Where: read after their count, each place is set before it is counted.
                var failedAt = FailedAt(slotOffset);
                if (written <= read)
                {
                    ulong missing = 0;
                    foreach (var gap in TakeFailed(s, notWritten, failedAt, read, read))
                        missing += gap.Lost;
                    if (missing > 0)
                        result.Add(new SlotEvents(s, _view.ReadUInt32(slotOffset + BlockLayout.SlotThreadId), Array.Empty<RawEvent>(), missing,
                            _readGeneration.TryGetValue(s, out uint known) ? known : UnknownGeneration));
                    ReadTo(s, started);
                    continue;
                }
                long slotBudget = budget;
                ulong first = Math.Max(read, written > ringSize ? written - ringSize : 0);
                ulong end = written - first > (ulong)budget ? first + (ulong)budget : written; // the events taken: [first, end)
                if (end < written)
                {
                    LeftUnread = true;
                    // The next read starts after it: always more than the budget, a slot read first every time kept the
                    // others out of all reads; it has its turn again after them.
                    _nextReadSlot = (s + 1) % (int)slots;
                    cut = true;
                }
                var events = new RawEvent[end - first];
                bool readable = true;
                long ringOffset = (long)((ulong)s * ringSize * BlockLayout.EventSize);
                for (ulong i = first; i < end;)
                {
                    ulong index = i % ringSize;
                    int count = (int)Math.Min(end - i, ringSize - index);
                    readable &= _events.ReadArray(ringOffset + (long)index * BlockLayout.EventSize, events, (int)(i - first), count);
                    i += (ulong)count;
                }
                // Events the writer overwrote while we were copying are not valid; also the one it may
                // be overwriting now (it writes event `after` over event `after - ringSize` before it
                // publishes after + 1).
                ulong after = _view.ReadUInt64(slotOffset + BlockLayout.SlotEventsWritten);
                ulong validFrom = after + 1 > ringSize ? after + 1 - ringSize : 0;
                int skip = validFrom > first ? (int)Math.Min(validFrom - first, (ulong)events.Length) : 0;
                if (skip > 0)
                    events = events.Skip(skip).ToArray();
                ulong lost = Math.Max(first, validFrom) - read;
                // The slot's header after the copy (the newest: a thread that took the slot while we
                // copied, its start is in it), read whole (not while a thread takes it). Not now: the
                // events are read again next time (read before, it could be an older generation's, or
                // a new generation's start with the old generation).
                // Nor are events that could not be read (their memory not seen committed): zeros, they looked like markers.
                if (!readable || ReadSlotHeader(slotOffset) is not var (threadId, headerGeneration, generationStart))
                {
                    LeftUnread = true;
                    if (!_unreadableSince.ContainsKey(s))
                        _unreadableSince[s] = started;
                    continue;
                }
                _unreadableSince.Remove(s);
                // Past what was lost: when the writer went round more than once while we copied
                // (validFrom > written), the next read starts there, not at `written` (it counted the
                // events between them as lost again).
                _eventsRead[s] = Math.Max(end, validFrom);
                // Whose they are. The slot tells where its generation's events begin (runtime: its
                // thread wrote events_written there before raising the generation): events from there
                // on are that generation's (a marker is put there if its thread wrote none: recording
                // was off when it came, or the marker was not written yet); events before it are an
                // older thread's: the generation at the read position (advanced at each marker), or,
                // not known (the first read of the slot, or one after lost events: a marker may have
                // been among them), the one before the batch's first marker, else none (left out). The
                // header alone named them after the thread that has the slot now.
                ulong position = end - (ulong)events.Length; // of events[0]
                bool startKnown = headerGeneration < 2 || generationStart != 0; // 0 from a runtime without it
                bool cursorKnown = _readGeneration.TryGetValue(s, out uint cursor) && lost == 0;
                int markerPut = int.MaxValue; // where a marker was put in
                if (startKnown && generationStart > position && generationStart < end &&
                    !(events[(int)(generationStart - position)].IsNewThread && events[(int)(generationStart - position)].Object == headerGeneration))
                {
                    var withMarker = new RawEvent[events.Length + 1];
                    int at = (int)(generationStart - position);
                    Array.Copy(events, withMarker, at);
                    withMarker[at] = new RawEvent { Tsc = at > 0 ? events[at - 1].Tsc : events[0].Tsc, Function = 0, Object = headerGeneration };
                    Array.Copy(events, at, withMarker, at + 1, events.Length - at);
                    events = withMarker;
                    markerPut = at;
                }
                int firstMarker = Array.FindIndex(events, e => e.IsNewThread);
                uint generation;
                bool overwritten = false;
                if (startKnown && position >= generationStart)
                    generation = headerGeneration;
                else if (cursorKnown)
                    generation = cursor;
                else if (firstMarker >= 0)
                    generation = (uint)events[firstMarker].Object - 1;
                else if (end < written && MarkerAhead(slotOffset, ringOffset, ringSize, end, written, startKnown, generationStart, headerGeneration, out overwritten) is uint next)
                    generation = next - 1; // read whole, the marker after them would have said it
                else if (end < written && overwritten)
                {
                    // The writer went round past the marker that names them while it was read: whose they are is not
                    // known any more, they are lost with the events overwritten after them (not left out as a thread's
                    // events of no kind).
                    lost += (ulong)events.Length;
                    events = Array.Empty<RawEvent>();
                    generation = UnknownGeneration;
                }
                else
                    generation = startKnown ? UnknownGeneration : headerGeneration; // an older runtime: as before
                // A marker put in makes one event more than the budget: the last event waits for the next read.
                if (events.Length > slotBudget && events.Length > 1 && !events[events.Length - 1].IsNewThread && _eventsRead[s] == end)
                {
                    events = events.Take(events.Length - 1).ToArray();
                    _eventsRead[s] = end - 1;
                    LeftUnread = true;
                    if (!cut)
                    {
                        _nextReadSlot = (s + 1) % (int)slots;
                        cut = true;
                    }
                }
                // The events, cut where some could not be written: those after such a place are not inside the calls before it
                // (the loss was put before all of them).
                int from = 0;
                foreach (var gap in TakeFailed(s, notWritten, failedAt, position, _eventsRead[s]))
                {
                    int index = (int)(gap.Position - position);
                    index = events.Length == 0 ? 0 : index >= markerPut ? index + 1 : index;
                    if (index > from)
                    {
                        Add(index);
                        lost = 0;
                    }
                    lost += gap.Lost;
                }
                Add(events.Length);
                _readGeneration[s] = generation;
                void Add(int to)
                {
                    var part = from == 0 && to == events.Length ? events : events.Skip(from).Take(to - from).ToArray();
                    result.Add(new SlotEvents(s, threadId, part, lost, generation, headerGeneration));
                    int lastMarker = Array.FindLastIndex(part, e => e.IsNewThread);
                    if (lastMarker >= 0)
                        generation = (uint)part[lastMarker].Object;
                    from = to;
                }
                budget -= events.Length;
                // Whole: up to now. Cut by the budget: up to its last event taken (the next one can have the same time).
                ReadTo(s, _eventsRead[s] >= written ? started : events.Length > 0 ? events[events.Length - 1].Tsc : 0);
            }
            Complete();
            return result;
        }

        (ulong Low, ulong High) FailedAt(long slotOffset) =>
            (_view.ReadUInt64(slotOffset + BlockLayout.SlotEventsFailedAt), _view.ReadUInt64(slotOffset + BlockLayout.SlotEventsFailedAt + 8));

        // The places where the slot's events could not be written, from `from` to `to` (the events read: what is missing right
        // after them too), in order, with how many (count: those not reported yet). Places before `from` (overwritten
        // since) at `from`. Each place once, with at least one event; what is at places further on is left for the read that
        // gets there.
        List<(ulong Position, ulong Lost)> TakeFailed(int slot, ulong count, (ulong Low, ulong High) at, ulong from, ulong to)
        {
            var places = new List<(ulong Position, ulong Lost)>();
            _failedAtSeen.TryGetValue(slot, out var seen);
            if (count == 0 && at == seen)
                return places;
            ulong beyond = 0, reported = 0;
            for (int n = 0; n < 128; n++)
            {
                ulong bit = 1UL << (n & 63);
                if (((n < 64 ? at.Low & ~seen.Low : at.High & ~seen.High) & bit) == 0)
                    continue;
                ulong position = (ulong)n * BlockLayout.RingCommitEvents;
                if (position > to)
                {
                    beyond++;
                    continue;
                }
                places.Add((Math.Max(position, from), 1));
                reported++;
                if (n < 64)
                    seen.Low |= bit;
                else
                    seen.High |= bit;
            }
            if (beyond == 0 && count > reported)
            {
                // The rest at the last place; none new: more at the place reported before (or an older runtime, that does not
                // say where): before these events.
                if (places.Count == 0)
                    places.Add((from, count));
                else
                    places[places.Count - 1] = (places[places.Count - 1].Position, 1 + count - reported);
                reported = count;
            }
            _failedAtSeen[slot] = seen;
            _failedSeen.TryGetValue(slot, out ulong before);
            _failedSeen[slot] = before + reported;
            return places;
        }

        /// <summary>All threads' events before this time (time stamp counter) have been read: a wait that ended before it has
        /// the signal that ended it among them (the runtime publishes a signal's event before it makes the call). 0: not known.
        /// A ring that can't be read for over a second is left out: see <see cref="AllReadTo"/>.</summary>
        public ulong CompleteTo { get; private set; }
        /// <summary>The same for all rings, without exception. Before <see cref="CompleteTo"/> while a ring can't be read for
        /// long: what is decided between the two is decided without that thread's events, no proof can be made of them.</summary>
        public ulong AllReadTo { get; private set; }
        readonly Dictionary<int, ulong> _readTo = new Dictionary<int, ulong>();          // ... per slot
        readonly Dictionary<int, ulong> _unreadableSince = new Dictionary<int, ulong>(); // a slot being taken: since when it is
        const double UnreadableSeconds = 1.0;

        /// <summary>The last <see cref="ReadEvents"/> left events in the rings that were there when it read: its budget
        /// ended, or a slot was being taken. Not events written after it (a running program always has some). After the
        /// program's end the reader is done only when this is false too: a full queue says nothing about the rings
        /// (68 of 10,000 events taken, the rest left, no loss reported).</summary>
        public bool LeftUnread { get; private set; }

        /// <summary><see cref="ReadEvents"/> after the program's end: when it takes nothing more but events are left, those as
        /// lost (<see cref="TakeUnreadAsLost"/>). Only once all events read were analysed, a large program's .pdb stayed
        /// locked until then.</summary>
        public List<SlotEvents> ReadEventsAtEnd(long budget)
        {
            var read = ReadEvents(budget);
            return read.Count == 0 && budget > 0 && LeftUnread ? TakeUnreadAsLost() : read;
        }

        /// <summary>After the program's end, when reads take nothing more but events are left (a slot it left being taken,
        /// whose header is never whole again): those events as lost, per slot, and the rings as read. Not left silently
        /// (the session ended without them, no loss shown).</summary>
        public List<SlotEvents> TakeUnreadAsLost()
        {
            var result = new List<SlotEvents>();
            LeftUnread = false;
            if (_events == null)
                return result;
            uint slots = Math.Min(_view.ReadUInt32(BlockLayout.ThreadCount), (uint)MaxThreads);
            for (int s = 0; s < slots; s++)
            {
                if (!Unread(s))
                    continue;
                long slotOffset = SlotOffset(s);
                ulong written = _view.ReadUInt64(slotOffset + BlockLayout.SlotEventsWritten);
                ulong failed = _view.ReadUInt64(slotOffset + BlockLayout.SlotEventsFailed);
                _eventsRead.TryGetValue(s, out ulong read);
                _failedSeen.TryGetValue(s, out ulong failedBefore);
                ulong lost = (written > read ? written - read : 0) + (failed > failedBefore ? failed - failedBefore : 0);
                _eventsRead[s] = Math.Max(read, written);
                _failedSeen[s] = Math.Max(failedBefore, failed);
                _failedAtSeen[s] = FailedAt(slotOffset); // their places with them: else the next read counted one again
                result.Add(new SlotEvents(s, _view.ReadUInt32(slotOffset + BlockLayout.SlotThreadId), Array.Empty<RawEvent>(), lost,
                    _readGeneration.TryGetValue(s, out uint known) ? known : UnknownGeneration));
            }
            return result;
        }

        /// <summary>Whether the rings have events not read, looked at now (<see cref="LeftUnread"/> is of the last read: not of
        /// one that was skipped, and false while one runs). Not while another thread reads.</summary>
        public bool AnyUnread()
        {
            if (_events == null)
                return false;
            int slots = (int)Math.Min(_view.ReadUInt32(BlockLayout.ThreadCount), (uint)MaxThreads);
            for (int s = 0; s < slots; s++)
                if (Unread(s))
                    return true;
            return false;
        }

        bool Unread(int s)
        {
            long slotOffset = SlotOffset(s);
            if (!_view.IsCommitted(slotOffset, BlockLayout.SlotHeaderSize))
                return false;
            _eventsRead.TryGetValue(s, out ulong read);
            _failedSeen.TryGetValue(s, out ulong failedBefore);
            return _view.ReadUInt64(slotOffset + BlockLayout.SlotEventsWritten) > read ||
                _view.ReadUInt64(slotOffset + BlockLayout.SlotEventsFailed) > failedBefore;
        }

        // The generation of the first marker after `from` (to `written`): a real one, or where the slot's generation
        // starts (generationStart: the reader puts a marker there); null: none. For a read cut short by its budget.
        // A marker read here counts only if the writer did not overwrite it meanwhile (checked as the slice: by where the
        // writer is after the read; an overwritten one named the events after a later thread).
        uint? MarkerAhead(long slotOffset, long ringOffset, ulong ringSize, ulong from, ulong written, bool startKnown, ulong generationStart, uint headerGeneration,
            out bool overwritten)
        {
            overwritten = false;
            ulong stop = startKnown && generationStart >= from && generationStart < written ? generationStart : written;
            var chunk = new RawEvent[4096];
            for (ulong i = from; i < stop;)
            {
                ulong index = i % ringSize;
                int count = (int)Math.Min(Math.Min(stop - i, ringSize - index), (ulong)chunk.Length);
                _events!.ReadArray(ringOffset + (long)index * BlockLayout.EventSize, chunk, 0, count);
                for (int k = 0; k < count; k++)
                    if (chunk[k].IsNewThread)
                        return Checked((uint)chunk[k].Object, out overwritten);
                i += (ulong)count;
            }
            return Checked(stop < written ? headerGeneration : (uint?)null, out overwritten); // stop < written: the slot's header
            // Whatever was found: only if nothing from `from` on was overwritten while it was read (a marker erased before
            // the one found, or before the generation start, would have named them).
            uint? Checked(uint? found, out bool gone)
            {
                ulong after = _view.ReadUInt64(slotOffset + BlockLayout.SlotEventsWritten);
                gone = (after + 1 > ringSize ? after + 1 - ringSize : 0) > from;
                return gone ? null : found;
            }
        }

        // ---- Reset: the counts the program had when the viewer started over (a breakpoint, Reset, continue: only
        // what happens after it). The tables only count up and belong to their threads: the viewer keeps what each pair had
        // then and shows the difference; a pair not called since is not there. A thread slot's counts start again with a new
        // thread (its generation), the old ones are not subtracted from them.
        readonly Dictionary<(int Slot, uint Generation, ulong Caller, ulong Callee), (ulong Count, ulong Ticks)> _baseline =
            new Dictionary<(int, uint, ulong, ulong), (ulong, ulong)>();
        readonly Dictionary<(int Slot, uint Generation), ulong> _baselineDropped = new Dictionary<(int, uint), ulong>();
        RawEdge[]? _baselineTable;
        bool _hasBaseline;

        /// <summary>The pair counts of all threads now are the zero from here on.</summary>
        public void CaptureBaseline()
        {
            uint slots = Math.Min(_view.ReadUInt32(BlockLayout.ThreadCount), (uint)MaxThreads);
            for (int s = 0; s < slots; s++)
            {
                long at = BlockLayout.HeaderSize + s * _slotSize;
                // As Read: a table not readable (its pages not committed yet) or taken by a new thread meanwhile is not
                // the zero of the generation; tried again a few times, else that thread's counts are shown whole.
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (ReadSlotHeader(at) is not var (threadId, generation, _) || generation == 0)
                        break;
                    int count = _pairsInOrder ? (int)Math.Min(_view.ReadUInt32(at + BlockLayout.SlotPairs), (uint)TableSize) : TableSize;
                    ulong dropped = _view.ReadUInt64(at + BlockLayout.SlotDropped);
                    var table = EdgeRoom(ref _baselineTable, count);
                    if (!_view.ReadArray(at + BlockLayout.SlotHeaderSize, table, 0, count) ||
                        ReadSlotHeader(at) is not var (threadAfter, generationAfter, _) || threadAfter != threadId || generationAfter != generation)
                        continue;
                    for (int i = 0; i < count; i++)
                        if (table[i].Callee != 0)
                            _baseline[(s, generation, table[i].Caller, table[i].Callee)] = (table[i].Count, table[i].Ticks);
                    _baselineDropped[(s, generation)] = dropped;
                    break;
                }
            }
            lock (_droppedSeen)
            {
                _droppedSeen.Clear(); // from here on
                _droppedTotal = 0;
            }
            _hasBaseline = true;
        }

        // The pair's counts without what was counted before. The pair stays, also with 0 calls: the thread's kind and
        // its main come from the pairs down from its root, called once long before (hidden, the page was empty).
        void ApplyBaseline(int slot, uint generation, ref RawEdge e)
        {
            if (!_hasBaseline || !_baseline.TryGetValue((slot, generation, e.Caller, e.Callee), out var before))
                return;
            e.Count = e.Count > before.Count ? e.Count - before.Count : 0;
            e.Ticks = e.Ticks > before.Ticks ? e.Ticks - before.Ticks : 0;
        }

        ulong DroppedSince(int slot, uint generation, ulong dropped)
        {
            if (!_hasBaseline || !_baselineDropped.TryGetValue((slot, generation), out ulong before))
                return dropped;
            return dropped > before ? dropped - before : 0;
        }

        EventWaitHandle? _rewake;

        /// <summary>
        /// Tells the runtime to make its shadow stacks anew (its watcher looks for this event every 200 ms, as when
        /// a viewer comes): the frames its threads are in now are announced again with their next recorded call.
        /// </summary>
        public void SignalRewake()
        {
            try
            {
                _rewake ??= new EventWaitHandle(false, EventResetMode.AutoReset, $"Local\\ThreadInsight_{Pid}_rewake");
                _rewake.Set();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is WaitHandleCannotBeOpenedException)
            {
            }
        }

        /// <summary>Opens the block of a process, or returns null if it has none (yet).</summary>
        public static SharedBlock? TryOpen(int pid)
        {
            MemoryMappedFile file;
            try
            {
                file = MemoryMappedFile.OpenExisting(BlockLayout.MappingName(pid), MemoryMappedFileRights.Read);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
            // The header first. The runtime only reserves the block and commits a slot when a thread
            // first takes it; a view of size 0 would end where the committed part ends now, and the
            // slots of threads started later would lie beyond it.
            var header = file.CreateViewAccessor(0, BlockLayout.HeaderSize, MemoryMappedFileAccess.Read);
            // The runtime writes the magic last, after the header is complete.
            for (int i = 0; i < 100 && header.ReadUInt32(0) != BlockLayout.Magic; i++)
                Thread.Sleep(10);
            if (header.ReadUInt32(0) != BlockLayout.Magic || !BlockLayout.Readable(header.ReadUInt32(BlockLayout.VersionOffset)))
            {
                // No block yet, or a program built with an older ThreadInsightRuntime.dll: rebuild it.
                header.Dispose();
                file.Dispose();
                return null;
            }
            long size = BlockLayout.HeaderSize + (long)header.ReadUInt32(BlockLayout.MaxThreads) *
                (BlockLayout.SlotHeaderSize + (long)header.ReadUInt32(BlockLayout.TableSize) * BlockLayout.EdgeSize);
            header.Dispose();
            var view = RawView.Map(file.SafeMemoryMappedFileHandle, size, write: false);
            return new SharedBlock(pid, file, view);
        }

        /// <summary>
        /// The process's block is complete (its magic written). A block that is still being made (the
        /// runtime asks whether a viewer waits, measures its clock) is no program to take yet: the
        /// viewer would stop waiting before the program knew it waits.
        /// </summary>
        public static bool IsReady(int pid)
        {
            try
            {
                using (var file = MemoryMappedFile.OpenExisting(BlockLayout.MappingName(pid), MemoryMappedFileRights.Read))
                using (var view = file.CreateViewAccessor(0, BlockLayout.HeaderSize, MemoryMappedFileAccess.Read))
                    return view.ReadUInt32(0) == BlockLayout.Magic;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Why a process's block can't be used, or null if it can (or has none).</summary>
        public static string? Problem(int pid)
        {
            try
            {
                using (var file = MemoryMappedFile.OpenExisting(BlockLayout.MappingName(pid), MemoryMappedFileRights.Read))
                using (var view = file.CreateViewAccessor(0, BlockLayout.HeaderSize, MemoryMappedFileAccess.Read))
                {
                    if (view.ReadUInt32(0) != BlockLayout.Magic)
                        return null; // still starting
                    uint version = view.ReadUInt32(BlockLayout.VersionOffset);
                    return BlockLayout.Readable(version) ? null
                        : $"built with {(version < BlockLayout.Version ? "an older" : "a newer")} ThreadInsightRuntime.dll (layout version {version}, " +
                          $"this viewer needs {BlockLayout.Version}): copy the current ThreadInsightRuntime.dll next to the program and restart it";
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>
        /// Processes with a ThreadInsight block, and processes that look like they should have one, with
        /// why they can't be watched (Problem; null: ready): a block the viewer may not open (the
        /// program runs as administrator), or ThreadInsightRuntime.dll next to the program without a block (it
        /// was built, not rebuilt, after switching ThreadInsight on).
        /// </summary>
        /// <param name="skip">Processes not to look at (those with a block before the viewer began to wait).</param>
        /// <param name="diagnose">Also the processes without a block that should have one (ThreadInsightRuntime.dll
        /// next to them: their file looked up, for each process without a block); not while waiting for
        /// the next program (every 50 ms).</param>
        public static List<(int Pid, string Name, string? Problem)> FindProcesses(ICollection<int>? skip = null, bool diagnose = true)
        {
            var result = new List<(int, string, string?)>();
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    if (skip != null && skip.Contains(p.Id))
                        continue;
                    try
                    {
                        using (MemoryMappedFile.OpenExisting(BlockLayout.MappingName(p.Id), MemoryMappedFileRights.Read))
                            result.Add((p.Id, p.ProcessName, Problem(p.Id)));
                    }
                    catch (UnauthorizedAccessException)
                    {
                        result.Add((p.Id, p.ProcessName, "runs as administrator: start the viewer as administrator too"));
                    }
                    catch (IOException)
                    {
                        string? image = diagnose ? ImagePath(p.Id) : null;
                        if (image != null && File.Exists(Path.Combine(Path.GetDirectoryName(image) ?? "", "ThreadInsightRuntime.dll")))
                            result.Add((p.Id, p.ProcessName, NoBlock(p)));
                    }
                }
            }
            return result;
        }

        // ThreadInsightRuntime.dll is next to the program, but its block can't be seen. Only a program with hooks loads it: loaded, the
        // block is there but not for this viewer (another session, a sandbox, another user); not loaded, it was built without
        // hooks. Its modules not readable: not known (it said "no hooks" for a program that had them, in a sandbox the viewer
        // was not in).
        static string NoBlock(Process p)
        {
            if (Is32Bit(p.Id))
                return Only64Bit; // a rebuild does not help, and its modules are not listed for a 64-bit viewer
            bool? loaded = null;
            try
            {
                loaded = p.Modules.Cast<ProcessModule>().Any(m => string.Equals(m.ModuleName, "ThreadInsightRuntime.dll", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException || e is NotSupportedException)
            {
            }
            return loaded switch
            {
                false => "ThreadInsightRuntime.dll is next to it, but it did not load it. Is Thread::Insight enabled for its project? Enable it, then rebuild the project",
                true => "it is built with Thread::Insight, but its block can't be opened from here: does it run in another session, a sandbox or as another user than the viewer?",
                null => "ThreadInsightRuntime.dll is next to it, but its block can't be opened: built without Thread::Insight (Rebuild, not Build), or it runs in another session, a sandbox or as another user than the viewer",
            };
        }

        public const string Only64Bit = "is a 32-bit program: Thread::Insight works with x64 programs only";

        /// <summary>A 32-bit program (false too when it can't be told: it ended, or no access).</summary>
        public static bool Is32Bit(int pid)
        {
            IntPtr process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (process == IntPtr.Zero)
                return false;
            try
            {
                return IsWow64Process(process, out bool wow64) && wow64;
            }
            finally
            {
                CloseHandle(process);
            }
        }

        // The program file of a process; works for elevated processes too (limited query access).
        public static string? ImagePath(int pid)
        {
            IntPtr process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
            if (process == IntPtr.Zero)
                return null;
            try
            {
                var path = new System.Text.StringBuilder(1024);
                int size = path.Capacity;
                return QueryFullProcessImageName(process, 0, path, ref size) ? path.ToString() : null;
            }
            finally
            {
                CloseHandle(process);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(int access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool QueryFullProcessImageName(IntPtr process, int flags, System.Text.StringBuilder path, ref int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool IsWow64Process(IntPtr process, out bool wow64);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        public BlockSnapshot Read() => Read(ref _table);

        // A buffer for a thread's pairs, as large as they need (a whole table's, 21 MB, was made for each reader, and most
        // threads have a few hundred pairs).
        static RawEdge[] EdgeRoom(ref RawEdge[]? buffer, int count)
        {
            if (buffer == null || buffer.Length < count)
            {
                int size = 1024;
                while (size < count)
                    size *= 2;
                buffer = new RawEdge[size];
            }
            return buffer;
        }
        [ThreadStatic] static RawEdge[]? t_slotTable; // ReadSlotTable's (called on two threads)
        volatile int _lastEdgeCount; // pairs of the last read (the next one's list made that large)

        /// <summary>The same with a buffer of the caller's (null at first; made larger when needed): for another thread.</summary>
        public BlockSnapshot Read(ref RawEdge[]? buffer)
        {
            uint slots = Math.Min(_view.ReadUInt32(BlockLayout.ThreadCount), (uint)MaxThreads);
            // As many as the last read had, and a little more: a list grown from empty made twice its size in arrays (420,000
            // pairs of MariaDB: 1.7 GB in two idle minutes).
            var edges = new List<SlotEdge>(_lastEdgeCount + _lastEdgeCount / 16 + 16);
            var slotInfo = new Dictionary<int, (uint, uint)>();
            var unavailable = new HashSet<int>();
            ulong dropped = 0;
            for (int s = 0; s < slots; s++)
            {
                long slot = BlockLayout.HeaderSize + s * _slotSize;
                // An unreadable slot is unknown, not the last thread seen there. A stale identity
                // with no edges retired its counts and could keep its old stack looking alive.
                if (ReadSlotHeader(slot) is not var (threadId, generation, _))
                {
                    unavailable.Add(s);
                    continue;
                }
                if (threadId == 0)
                {
                    slotInfo[s] = (threadId, generation);
                    // Its thread ended (its calls stay in the call trees): no need to copy its table. Its last count of
                    // calls not counted, as long as the slot still has it (a new thread sets it to 0).
                    ulong endedDropped = _view.ReadUInt64(slot + BlockLayout.SlotDropped);
                    if (ReadSlotHeader(slot) is var (threadNow, generationNow, _) && threadNow == 0 && generationNow == generation)
                        NoteDropped(s, generation, endedDropped);
                    continue;
                }
                ulong slotDropped = _view.ReadUInt64(slot + BlockLayout.SlotDropped);
                // A new pair is published by writing Callee last; Callee is the first field, so a
                // forward copy that sees Callee != 0 also sees the Caller written before it.
                // Layout 4: the pairs it has (a waiting thread has a few hundred; its whole table,
                // 640 KB, was copied on every update). Layout 3: the whole table, a hash table.
                int count = _pairsInOrder ? (int)Math.Min(_view.ReadUInt32(slot + BlockLayout.SlotPairs), (uint)TableSize) : TableSize;
                // Not readable (pages not seen committed yet; a table is committed as its pairs come): unknown
                // this time, not an empty table (that retired the thread's counts).
                var table = EdgeRoom(ref buffer, count);
                bool whole = _view.ReadArray(slot + BlockLayout.SlotHeaderSize, table, 0, count);
                // The table may have been cleared/reused after the first whole header. Do not attach
                // a mixture of two threads' pairs to either generation, or retire an incomplete copy.
                if (!whole || ReadSlotHeader(slot) is not var (threadAfter, generationAfter, _) ||
                    threadAfter != threadId || generationAfter != generation)
                {
                    unavailable.Add(s);
                    continue;
                }
                slotInfo[s] = (threadId, generation);
                NoteDropped(s, generation, slotDropped);
                for (int i = 0; i < count; i++)
                    if (table[i].Callee != 0)
                    {
                        ApplyBaseline(s, generation, ref table[i]);
                        edges.Add(new SlotEdge(s, threadId, table[i]));
                    }
            }
            lock (_droppedSeen)
                dropped = _droppedTotal;
            _lastEdgeCount = edges.Count;
            return new BlockSnapshot(_clock.Elapsed.TotalSeconds, slots, _view.ReadUInt32(BlockLayout.ActiveThreads),
                _view.ReadUInt32(BlockLayout.OverflowThreads), dropped, edges, slotInfo, unavailable);
        }

        // Calls not counted: the total of all threads seen, also those that ended and whose slots a new thread took (summed
        // over the live slots only, the warning went away with the thread that had them). Per
        // slot its thread's (generation's) last count seen: a new generation leaves the old count in the total.
        readonly Dictionary<int, (uint Generation, ulong Count)> _droppedSeen = new Dictionary<int, (uint, ulong)>();
        ulong _droppedTotal;

        void NoteDropped(int slot, uint generation, ulong dropped)
        {
            ulong since = DroppedSince(slot, generation, dropped);
            lock (_droppedSeen)
            {
                if (_droppedSeen.TryGetValue(slot, out var seen))
                {
                    if (generation < seen.Generation || generation == seen.Generation && since <= seen.Count)
                        return; // an older read (another thread's), or nothing new
                    _droppedTotal += generation == seen.Generation ? since - seen.Count : since;
                }
                else
                    _droppedTotal += since;
                _droppedSeen[slot] = (generation, since);
            }
        }

        /// <summary>
        /// A slot's pairs also when its thread ended (Read skips ended slots): they stay until another
        /// thread takes the slot. For the kind of a thread that ended before an update saw it.
        /// </summary>
        public List<SlotEdge> ReadSlotEdges(int s) => ReadEndedSlot(s)?.Edges ?? new List<SlotEdge>();

        // Ended threads' final pairs, taken by the drainer soon after their end (CaptureEnded): the runtime gives a freed slot
        // to a new thread after 2 s (kSlotRestMs), which clears its table, and an update can come later than that (behind
        // under load; paced while the program is quiet: endcounts lost 3 of its 20 threads' counts). Then the
        // counts of the thread's last analysis were kept instead of its final ones.
        readonly object _finalsLock = new object();
        readonly List<(int Slot, uint Generation, List<SlotEdge> Edges)> _finals = new List<(int, uint, List<SlotEdge>)>();
        uint[]? _finalTaken; // per slot: the generation whose final pairs were taken (drainer thread only)

        /// <summary>The drainer: the final pairs of threads that ended since it last looked.</summary>
        public void CaptureEnded()
        {
            uint slots = Math.Min(_view.ReadUInt32(BlockLayout.ThreadCount), (uint)MaxThreads);
            _finalTaken ??= new uint[MaxThreads];
            for (int s = 0; s < slots; s++)
            {
                if (ReadSlotHeader(BlockLayout.HeaderSize + s * _slotSize) is not var (threadId, generation, _) || threadId != 0 ||
                    generation == 0 || _finalTaken[s] == generation)
                    continue;
                // Not readable now (a new thread takes the slot): tried again; gone, the update's fallback (ReadEndedSlot, then
                // the counts of the last analysis).
                // Its last count of calls not counted too: a new thread in the slot sets it to 0 (the status bar told fewer).
                ulong dropped = _view.ReadUInt64(BlockLayout.HeaderSize + s * _slotSize + BlockLayout.SlotDropped);
                if (ReadEndedSlot(s) is var (edges, taken) && taken == generation)
                {
                    NoteDropped(s, generation, dropped); // read before the table, the header the same after it (ReadEndedSlot)
                    _finalTaken[s] = generation;
                    lock (_finalsLock)
                        _finals.Add((s, generation, edges));
                }
            }
        }

        /// <summary>The final pairs taken by the drainer for which <paramref name="ready"/> says yes (the others stay).</summary>
        public List<(int Slot, uint Generation, List<SlotEdge> Edges)> TakeFinals(Func<int, uint, bool> ready)
        {
            var taken = new List<(int, uint, List<SlotEdge>)>();
            lock (_finalsLock)
                _finals.RemoveAll(f =>
                {
                    if (!ready(f.Slot, f.Generation))
                        return false;
                    taken.Add(f);
                    return true;
                });
            return taken;
        }

        /// <summary>
        /// An ended thread's final pairs and its slot's generation; null when another thread took the
        /// slot while they were read (its table was cleared for that one).
        /// </summary>
        public (List<SlotEdge> Edges, uint Generation)? ReadEndedSlot(int s)
        {
            if (s < 0 || s >= Math.Min(_view.ReadUInt32(BlockLayout.ThreadCount), (uint)MaxThreads))
                return null;
            long at = BlockLayout.HeaderSize + s * _slotSize;
            // Its thread ended (thread id 0), no new thread taking the slot (taking: its table is being
            // cleared), the same before and after: a half cleared table looked whole.
            if (ReadSlotHeader(at) is not var (threadId, generation, _) || threadId != 0)
                return null;
            var edges = ReadSlotTable(s, generation);
            return edges != null && ReadSlotHeader(at) is var (threadAfter, generationAfter, _) && threadAfter == 0 && generationAfter == generation
                ? (edges, generation) : ((List<SlotEdge>, uint)?)null;
        }

        // null: the table not readable (as Read). With the id the thread had (0: it was never seen running).
        List<SlotEdge>? ReadSlotTable(int s, uint generation)
        {
            var edges = new List<SlotEdge>();
            if (s < 0 || s >= Math.Min(_view.ReadUInt32(BlockLayout.ThreadCount), (uint)MaxThreads))
                return edges;
            long slot = BlockLayout.HeaderSize + s * _slotSize;
            int count = _pairsInOrder ? (int)Math.Min(_view.ReadUInt32(slot + BlockLayout.SlotPairs), (uint)TableSize) : TableSize;
            var table = EdgeRoom(ref t_slotTable, count);
            uint thread = ThreadOf(s, generation);
            if (!_view.ReadArray(slot + BlockLayout.SlotHeaderSize, table, 0, count))
                return null;
            for (int i = 0; i < count; i++)
                if (table[i].Callee != 0)
                {
                    ApplyBaseline(s, generation, ref table[i]);
                    edges.Add(new SlotEdge(s, thread, table[i]));
                }
            return edges;
        }

        // Per program: the block that switched its recording on last. A block closed late (its session's drainer was still
        // reading, it closes the block when it ends) switched off the recording of a newer session of the same program:
        // only the last one to switch it on switches it off.
        static readonly Dictionary<int, SharedBlock> s_recordingOwner = new Dictionary<int, SharedBlock>();

        public void Dispose()
        {
            lock (s_recordingOwner)
            {
                if (!s_recordingOwner.TryGetValue(Pid, out var last) || ReferenceEquals(last, this))
                {
                    s_recordingOwner.Remove(Pid);
                    if (_header != null)
                    {
                        try
                        {
                            _header.Write(BlockLayout.RecordEvents, 0u); // don't leave the program recording
                        }
                        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ObjectDisposedException)
                        {
                        }
                    }
                }
            }
            _rewake?.Dispose();
            _header?.Dispose();
            _writable?.Dispose();
            _events?.Dispose();
            _eventsFile?.Dispose();
            _view.Dispose();
            _file.Dispose();
        }
    }
}
