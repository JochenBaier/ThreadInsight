// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ThreadInsight.Core
{
    /// <summary>What a hooked OS function does (lv::OsKind in lv_shared.h).</summary>
    public enum OsKind
    {
        None = 0,
        Read = 1,     // ReadFile, recv, WSARecv, recvfrom
        Write = 2,    // WriteFile, send, WSASend, sendto
        Open = 3,     // CreateFile
        Accept = 4,
        Connect = 5,
        Wait = 6,     // WaitForSingleObject, SleepConditionVariableSRW, WaitOnAddress, ...
        Sleep = 7,
        Poll = 8,     // select, WSAPoll, GetQueuedCompletionStatus: waits for I/O
        Message = 9,  // GetMessage, MsgWaitForMultipleObjects
        Control = 10, // DeviceIoControl
        Flush = 11,
        Signal = 12,  // SetEvent, WakeConditionVariable, PostMessage, ...: wakes a thread waiting on the object
        Lock = 13,    // EnterCriticalSection, AcquireSRWLock*: recorded only when the lock is taken (a wait)
        Start = 14,   // CreateThread (also std::thread, _beginthreadex): starts a thread
        ApcRun = 15,  // an APC queued by QueueUserAPC starts to run (its object: the token of that QueueUserAPC call)
        PoolRun = 16, // a Windows thread pool callback starts to run (its object: the token of its submit; 0: none)
    }

    public enum HandleKind
    {
        Unknown = 0,
        File = 1,
        Pipe = 2,
        Socket = 3,
        Console = 4,
        Device = 5,
        Timer = 6,    // a waitable timer, named when it was set ("timer every 50 ms")
        Mutex = 7,    // a mutex, named when it was made or opened: its owner is told from the events (StoryBuilder.MutexOwners)
    }

    public static class OsKinds
    {
        /// <summary>Work given to the Windows thread pool (its object: a token its callback's run has too).</summary>
        public static bool IsPoolSubmit(string api) =>
            api == "SubmitThreadpoolWork" || api == "TrySubmitThreadpoolCallback" || api == "QueueUserWorkItem";

        /// <summary>The kind of the Windows thread pool's threads: one, whatever callbacks each ran.</summary>
        public const string WindowsPool = "Windows thread pool";

        /// <summary>Calls that move data in or out of the program.</summary>
        public static bool IsIo(OsKind k) =>
            k == OsKind.Read || k == OsKind.Write || k == OsKind.Open || k == OsKind.Accept || k == OsKind.Connect ||
            k == OsKind.Poll || k == OsKind.Control || k == OsKind.Flush;

        /// <summary>Data goes out (to a file, a socket, the console).</summary>
        public static bool IsOutput(OsKind k) => k == OsKind.Write || k == OsKind.Flush || k == OsKind.Connect;

        /// <summary>Data comes in, or a client: what a thread waiting in it wakes up for.</summary>
        public static bool IsInput(OsKind k) => k == OsKind.Read || k == OsKind.Accept || k == OsKind.Poll;

        /// <summary>A call a thread waits in (for another thread, time, input or messages).</summary>
        public static bool IsWait(OsKind k) =>
            k == OsKind.Wait || k == OsKind.Sleep || k == OsKind.Poll || k == OsKind.Read || k == OsKind.Accept ||
            k == OsKind.Message || k == OsKind.Connect || k == OsKind.Lock;
    }

    /// <summary>A handle the program used, named by the runtime (HandleInfo in lv_shared.h).</summary>
    public sealed class OsHandle
    {
        public OsHandle(ulong handle, HandleKind kind, bool accepted, int localPort, string name, ulong since = 0, bool closed = false)
        {
            Closed = closed;
            Since = since;
            Handle = handle;
            Kind = kind;
            Accepted = accepted;
            LocalPort = localPort;
            Name = name;
        }

        public ulong Handle { get; }
        public HandleKind Kind { get; }
        public bool Accepted { get; }  // a socket from accept(): Name is the client
        public int LocalPort { get; }
        public string Name { get; }    // file path, "127.0.0.1:52501", "udp :5000", "console", ...
        public ulong Since { get; }    // the tsc when it was named: calls before are another handle's of this value (0: not known)
        public bool Closed { get; }    // from the naming log: closed at Since (no name from then on)

        /// <summary>
        /// The outside thing a person would name: files by folder and extension ("output\*.md": a
        /// program writing page_00.md ... page_09.md writes one kind of file), clients of a server by
        /// its port, other sockets by their peer.
        /// </summary>
        public string Endpoint => _endpoint ??= EndpointName(); // (asked for at every I/O call)
        string? _endpoint;
        string EndpointName()
        {
            switch (Kind)
            {
                case HandleKind.File:
                    string folder = Path.GetFileName(Path.GetDirectoryName(Name) ?? "") ?? "";
                    string ext = Path.GetExtension(Name);
                    return $"files {(folder.Length > 0 ? folder + "\\" : "")}*{ext}";
                case HandleKind.Socket:
                    // A web request (WinHTTP) by its server: "web example.com".
                    if (Uri.TryCreate(Name, UriKind.Absolute, out var url) && (url.Scheme == "http" || url.Scheme == "https"))
                        return $"web {url.Host}";
                    if (Name.StartsWith("udp ", StringComparison.Ordinal))
                        return Name;
                    // A listening socket waits for the same clients its accepted sockets talk to.
                    return Accepted || Name.StartsWith("listening", StringComparison.Ordinal) ? $"clients on :{LocalPort}" : $"socket {Name}";
                default:
                    return Name;
            }
        }
    }

    /// <summary>
    /// The runtime's OS call block "Local\ThreadInsight_&lt;pid&gt;_os": which callee addresses are
    /// hooked OS functions, and the names of the handles the program used.
    /// </summary>
    public sealed class OsBlock : IDisposable, IOsState
    {
        const uint Magic = 0x3253564C, OldMagic = 0x3153564C; // "LVS2", "LVS1" (names of 112 characters)
        const int HeaderSize = 64, ApiSize = 64, MaxApis = 64, LockOwnerSize = 16, ThreadStartSize = 144;

        readonly MemoryMappedFile _file;
        readonly MemoryMappedViewAccessor _view;
        readonly int _handleCount;
        readonly int _lockCount; // 0: a runtime without the lock owner table
        readonly int _threadCount; // 0: a runtime without the thread start table
        byte[] _starts = Array.Empty<byte>();
        uint[]? _startSeen; // per thread start entry: the seq read last (an entry read once is not read again until it changes)
        readonly Dictionary<uint, (uint Creator, ulong[] Frames, bool Loading)> _creators = new Dictionary<uint, (uint, ulong[], bool)>();
        byte[] _locks = Array.Empty<byte>();
        volatile Dictionary<ulong, (OsKind Kind, string Name)> _apis = new Dictionary<ulong, (OsKind, string)>();
        readonly Dictionary<ulong, OsHandle> _handles = new Dictionary<ulong, OsHandle>();
        readonly int HandleSize; // HandleInfo: the handle, kind, ... (24 bytes), the name, when it was named (8 bytes)
        readonly byte[] _entry;        // the naming log's records (drainer thread, under _history)
        readonly byte[] _refreshEntry; // the handle table's (poll thread, Refresh)
        readonly uint[] _tableSeen;    // ... each entry's seq when read last
        readonly HashSet<ulong> _muted = new HashSet<ulong>();
        /// <summary>Functions muted so far, and how many the runtime's table holds.</summary>
        public int MutedCount { get { lock (_muted) return _muted.Count; } }
        public bool IsMuted(ulong function) { lock (_muted) return _muted.Contains(function); }
        public int MutedMax => _muteSize / 2;
        /// <summary>The functions muted now (for a recording).</summary>
        public List<ulong> MutedNow() { lock (_muted) return _muted.ToList(); }
        readonly int _muteSize; // entries of the runtime's mute table (a power of two; 1024 in older runtimes)
        readonly int _muteBits;
        readonly int _readCount; // entries of the reader position table (0: an older runtime)
        readonly int _logSize;   // records of the naming log (0: an older runtime)
        uint _logRead;
        // Per handle value: its names and closes from the naming log, oldest first (the table has only
        // the latest name; a socket opened and closed between two looks got its value's earlier name).
        readonly Dictionary<ulong, List<OsHandle>> _history = new Dictionary<ulong, List<OsHandle>>();
        readonly HashSet<int> _listening = new HashSet<int>();
        const int MaxHistory = 256;

        /// <summary>Reads the naming log's new records (the drainer calls it often: the log is a ring).</summary>
        public void ReadNameLog()
        {
            if (_logSize == 0)
                return;
            lock (_history)
            {
                uint written = _view.ReadUInt32(36);
                if (written - _logRead > (uint)_logSize)
                    _logRead = written - (uint)_logSize; // overrun: the oldest are gone
                long log = HeaderSize + (long)MaxApis * ApiSize + (long)_handleCount * HandleSize + _muteSize * 8L + (long)_lockCount * LockOwnerSize +
                    (long)_threadCount * ThreadStartSize + (long)_readCount * 8;
                for (; _logRead != written; _logRead++)
                {
                    long at = log + (long)(_logRead % (uint)_logSize) * HandleSize;
                    uint seq = _view.ReadUInt32(at + 12);
                    if ((seq & 1) != 0)
                        break; // being written: next time
                    _view.ReadArray(at, _entry, 0, HandleSize);
                    if (_view.ReadUInt32(at + 12) != seq)
                        break;
                    var h = Entry(_entry);
                    if (h.Kind == HandleKind.Socket && h.Name.StartsWith("listening", StringComparison.Ordinal) && h.LocalPort != 0)
                        _listening.Add(h.LocalPort);
                    if (!_history.TryGetValue(h.Handle, out var list))
                        _history[h.Handle] = list = new List<OsHandle>();
                    list.Add(h);
                    if (list.Count > MaxHistory)
                        list.RemoveRange(0, list.Count - MaxHistory);
                }
            }
        }

        /// <summary>
        /// The name a handle had at a time (tsc), from the naming log: Known false when the log has
        /// nothing of it (an older runtime, or named before the log's oldest record): then the table's.
        /// </summary>
        public (bool Known, OsHandle? Handle) HandleAt(ulong handle, ulong tsc)
        {
            lock (_history)
            {
                if (!_history.TryGetValue(handle, out var list) || list.Count == 0 || list[0].Since > tsc && list[0].Closed)
                    return (false, null);
                OsHandle? found = null;
                foreach (var h in list)
                    if (h.Since <= tsc)
                        found = h;
                if (found == null || found.Closed)
                    return (true, null);
                // A socket on a port the program listens on is one of its clients (see Refresh).
                if (found.Kind == HandleKind.Socket && !found.Accepted && _listening.Contains(found.LocalPort) && !found.Name.StartsWith("listening", StringComparison.Ordinal))
                    found = new OsHandle(found.Handle, found.Kind, true, found.LocalPort, found.Name, found.Since);
                return (true, found);
            }
        }

        static string NameOf(byte[] entry)
        {
            int end = 24, last = entry.Length - 8;
            while (end < last && (entry[end] | entry[end + 1]) != 0)
                end += 2;
            return Encoding.Unicode.GetString(entry, 24, end - 24);
        }

        static OsHandle Entry(byte[] entry)
        {
            ulong handle = BitConverter.ToUInt64(entry, 0);
            var name = NameOf(entry);
            uint kindBits = BitConverter.ToUInt32(entry, 8);
            return new OsHandle(handle, (HandleKind)(kindBits & 0xFF), BitConverter.ToUInt32(entry, 16) != 0, (int)BitConverter.ToUInt32(entry, 20), name,
                BitConverter.ToUInt64(entry, entry.Length - 8), (kindBits & ClosedFlag) != 0);
        }
        const uint ClosedFlag = 0x100; // kHandleClosed

        /// <summary>At a program's start: its threads wait for the reader when their ring is full (see SetRead).</summary>
        public void SetHold(bool hold)
        {
            if (_writable && _readCount > 0)
                _view.Write(28, hold ? 1u : 0u);
        }

        /// <summary>The reader is reading (now), after it published how far it read each slot (SetRead): the runtime mutes
        /// more for a thread whose ring is far from read (OsHeader::reader_tick). Not reading: the runtime stops trusting
        /// the positions (false: 0 at once; else a second after the last tick).</summary>
        public void SetReaderTick(bool reading = true)
        {
            if (!_writable || _readCount == 0)
                return;
            uint tick = (uint)Environment.TickCount;
            _view.Write(40, reading ? (tick == 0 ? 1u : tick) : 0u);
        }

        /// <summary>How far the reader has read a slot's ring (events).</summary>
        public void SetRead(int slot, ulong read)
        {
            if (!_writable || slot < 0 || slot >= _readCount)
                return;
            long table = HeaderSize + (long)MaxApis * ApiSize + (long)_handleCount * HandleSize + _muteSize * 8L + (long)_lockCount * LockOwnerSize +
                (long)_threadCount * ThreadStartSize;
            _view.Write(table + slot * 8L, read);
        }
        readonly bool _writable;

        OsBlock(int pid, MemoryMappedFile file, MemoryMappedViewAccessor view, bool writable)
        {
            var process = OpenProcess(VmRead, false, pid);
            if (process.IsInvalid)
                process.Dispose();
            else
                _process = process;
            _file = file;
            _view = view;
            _writable = writable;
            HandleSize = view.ReadUInt32(0) == OldMagic ? 256 : 576;
            _entry = new byte[HandleSize];
            _refreshEntry = new byte[HandleSize];
            _handleCount = (int)view.ReadUInt32(8);
            _tableSeen = new uint[_handleCount];
            _lockCount = (int)view.ReadUInt32(12);
            _threadCount = (int)view.ReadUInt32(16);
            _readCount = (int)view.ReadUInt32(24);
            _logSize = (int)view.ReadUInt32(32);
            uint mute = view.ReadUInt32(20);
            _muteSize = mute != 0 && (mute & (mute - 1)) == 0 ? (int)mute : 1024;
            while (1 << _muteBits < _muteSize)
                _muteBits++;
            // Functions an earlier viewer muted (a re-attach): muted in the runtime, so known as such
            // here too (their counts come from the pair table, not from their events).
            long table = MuteTableOffset;
            for (int i = 0; i < _muteSize; i++)
                if (view.ReadUInt64(table + i * 8L) is ulong f && f != 0)
                    _muted.Add(f);
        }

        long MuteTableOffset => HeaderSize + (long)MaxApis * ApiSize + (long)_handleCount * HandleSize;

        public static OsBlock? TryOpen(int pid)
        {
            try
            {
                // Writable for the mute table; read-only still names OS calls and handles.
                bool writable = true;
                MemoryMappedFile file;
                try
                {
                    file = MemoryMappedFile.OpenExisting($"Local\\ThreadInsight_{pid}_os", MemoryMappedFileRights.ReadWrite);
                }
                catch (UnauthorizedAccessException)
                {
                    writable = false;
                    file = MemoryMappedFile.OpenExisting($"Local\\ThreadInsight_{pid}_os", MemoryMappedFileRights.Read);
                }
                var view = file.CreateViewAccessor(0, 0, writable ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
                if (view.ReadUInt32(0) is not (Magic or OldMagic))
                {
                    view.Dispose();
                    file.Dispose();
                    return null;
                }
                return new OsBlock(pid, file, view, writable);
            }
            catch (Exception e) when (e is FileNotFoundException || e is UnauthorizedAccessException || e is IOException)
            {
                return null; // a program built with a runtime without OS hooks
            }
        }

        /// <summary>Hooked OS functions by address (Edge.Callee of their calls).</summary>
        public IReadOnlyDictionary<ulong, (OsKind Kind, string Name)> Apis => _apis;

        // APIs are filled in once their DLL is loaded (e.g. Winsock later). The dictionary is replaced, not changed: the
        // drainer looks functions up in it (MuteEarly) while the update reads new ones.
        internal void ReadApis()
        {
            lock (_apisLock)
            {
                HashSet<ulong>? signals = null;
                Dictionary<ulong, (OsKind, string)>? apis = null;
                for (int i = 0; i < MaxApis; i++)
                {
                    long at = HeaderSize + (long)i * ApiSize;
                    ulong address = _view.ReadUInt64(at);
                    if (address == 0 || _apis.ContainsKey(address))
                        continue;
                    var name = new byte[48];
                    _view.ReadArray(at + 16, name, 0, 48);
                    int length = Array.IndexOf(name, (byte)0);
                    (apis ??= new Dictionary<ulong, (OsKind, string)>(_apis))[address] =
                        ((OsKind)_view.ReadUInt32(at + 8), Encoding.ASCII.GetString(name, 0, length < 0 ? 48 : length));
                    if ((_view.ReadUInt32(at + 12) & ApiThin) != 0)
                        (signals ??= new HashSet<ulong>(_signals)).Add(address);
                }
                if (signals != null)
                    _signals = signals; // (before the names: a function known by name is known as a signal too)
                if (apis != null)
                    _apis = apis;
            }
        }
        readonly object _apisLock = new object();
        const uint ApiThin = 1; // kOsApiThin
        volatile HashSet<ulong> _signals = new HashSet<ulong>(); // replaced, not changed (as _apis)

        public bool IsSignal(ulong api) => _signals.Contains(api);

        /// <summary>Named handles by value (Edge.LastObject / event object of OS calls).</summary>
        public IReadOnlyDictionary<ulong, OsHandle> Handles => _handles;

        /// <summary>Reads what the runtime added since the last call.</summary>
        public void Refresh()
        {
            ReadNameLog();
            ReadApis();

            long table = HeaderSize + (long)MaxApis * ApiSize;
            var entry = _refreshEntry; // not _entry: the drainer decodes the naming log into that meanwhile
            for (int i = 0; i < _handleCount; i++)
            {
                long at = table + (long)i * HandleSize;
                uint seq = _view.ReadUInt32(at + 12);
                if ((seq & 1) != 0 || seq == _tableSeen[i])
                    continue; // being written, empty, or as it was
                _view.ReadArray(at, entry, 0, HandleSize);
                if (_view.ReadUInt32(at + 12) != seq)
                    continue;
                _tableSeen[i] = seq;
                ulong handle = BitConverter.ToUInt64(entry, 0);
                var name = NameOf(entry);
                // A closed handle keeps its name: it names the calls made with it before the close. Closed: so marked
                // (a timer's value used again for an unnamed event is no timer; LoopbackPairs leaves closed sockets out).
                var kind = (HandleKind)(BitConverter.ToUInt32(entry, 8) & 0xFF);
                bool closed = (BitConverter.ToUInt32(entry, 8) & ClosedFlag) != 0;
                bool accepted = BitConverter.ToUInt32(entry, 16) != 0;
                int port = (int)BitConverter.ToUInt32(entry, 20);
                ulong since = BitConverter.ToUInt64(entry, entry.Length - 8);
                if (!_handles.TryGetValue(handle, out var known) || known.Name != name || known.Kind != kind || known.Since != since || known.Closed != closed)
                    _handles[handle] = new OsHandle(handle, kind, accepted, port, name, since, closed);
            }

            // A socket on a port the program listens on is one of its clients, also when it did not
            // come from accept(): asio and other IOCP servers take them with AcceptEx, which the
            // runtime does not hook, so it names them by their peer only ("127.0.0.1:54984").
            var listening = new HashSet<int>();
            foreach (var h in _handles.Values)
                if (h.Kind == HandleKind.Socket && h.Name.StartsWith("listening", StringComparison.Ordinal) && h.LocalPort != 0)
                    listening.Add(h.LocalPort);
            if (listening.Count > 0)
                foreach (var h in _handles.Values.Where(h => h.Kind == HandleKind.Socket && !h.Accepted && listening.Contains(h.LocalPort) &&
                    !h.Name.StartsWith("listening", StringComparison.Ordinal)).ToList())
                    _handles[h.Handle] = new OsHandle(h.Handle, h.Kind, true, h.LocalPort, h.Name, h.Since, h.Closed);
        }

        /// <summary>
        /// Who holds a lock now (lock address -> thread id): SRW locks taken exclusively from the runtime's table (LockOwner
        /// in lv_shared.h; empty with a runtime without it), critical sections from the program itself.
        /// </summary>
        /// <param name="sections">The critical sections waited for now.</param>
        public LockOwners ReadLockOwners(IReadOnlyCollection<ulong> sections)
        {
            ulong from = Tsc.Now ?? 0;
            var owners = ReadLockTable();
            ReadSections(sections, owners);
            return new LockOwners(owners, from, from == 0 ? 0 : Tsc.Now ?? 0);
        }

        // A critical section says itself who has it.
        void ReadSections(IReadOnlyCollection<ulong> sections, Dictionary<ulong, uint> owners)
        {
            foreach (ulong gone in _sectionOwners.Keys.Where(k => !sections.Contains(k)).ToList())
                _sectionOwners.Remove(gone);
            foreach (ulong section in sections)
            {
                owners.Remove(section);
                // RTL_CRITICAL_SECTION (x64): OwningThread at 16, the thread's id; 0 while nobody has it.
                if (_process != null && ReadProcessMemory(_process, (IntPtr)(long)(section + 16), out ulong owner, (IntPtr)8, out var read) && read == (IntPtr)8)
                    _sectionOwners[section] = (uint)owner;
                // Not to be read: the program has ended, its last owner stays.
                if (_sectionOwners.TryGetValue(section, out uint last) && last != 0)
                    owners[section] = last;
            }
        }
        readonly Dictionary<ulong, uint> _sectionOwners = new Dictionary<ulong, uint>(); // of the sections waited for, as read last
        readonly SafeProcessHandle? _process; // to read them; null: no access (their owners are not known then)

        [DllImport("kernel32.dll")]
        static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
        const uint VmRead = 0x0010;

        [DllImport("kernel32.dll")]
        static extern bool ReadProcessMemory(SafeProcessHandle process, IntPtr address, out ulong value, IntPtr size, out IntPtr read);

        Dictionary<ulong, uint> ReadLockTable()
        {
            var owners = new Dictionary<ulong, uint>();
            if (_lockCount == 0)
                return owners;
            if (_locks.Length != _lockCount * LockOwnerSize)
                _locks = new byte[_lockCount * LockOwnerSize];
            long table = HeaderSize + (long)MaxApis * ApiSize + (long)_handleCount * HandleSize + _muteSize * 8L;
            _view.ReadArray(table, _locks, 0, _locks.Length);
            for (int i = 0; i < _lockCount; i++)
            {
                if (BitConverter.ToUInt64(_locks, i * LockOwnerSize) == 0 || BitConverter.ToUInt32(_locks, i * LockOwnerSize + 8) == 0)
                    continue;
                // The entry again, between two reads of its seq: lock and owner of one write (read apart, a lock's
                // address went with another lock's owner). 0: a runtime without it.
                long at = table + (long)i * LockOwnerSize;
                uint before = _view.ReadUInt32(at + 12);
                if ((before & 1) != 0)
                    continue; // being written: read next time
                System.Threading.Thread.MemoryBarrier();
                ulong lockAddress = _view.ReadUInt64(at);
                uint owner = _view.ReadUInt32(at + 8);
                System.Threading.Thread.MemoryBarrier();
                if (_view.ReadUInt32(at + 12) != before)
                    continue;
                if (lockAddress != 0 && owner != 0)
                    owners[lockAddress] = owner;
            }
            return owners;
        }

        /// <summary>
        /// Which thread started which (thread id -> the thread id that started it, and the functions it
        /// was in then, innermost first), from the runtime's
        /// table of CreateThread calls (ThreadStart in lv_shared.h): also the starts before the
        /// reader attached, as far as the ring still has them (they are kept here once read). Empty
        /// with a runtime without the table.
        /// </summary>
        const uint StartedLoading = 0x80000000; // lv::kStartedLoading

        public IReadOnlyDictionary<uint, (uint Creator, ulong[] Frames, bool Loading)> ReadThreadStarts()
        {
            if (_threadCount == 0)
                return _creators;
            if (_starts.Length != _threadCount * ThreadStartSize)
                _starts = new byte[_threadCount * ThreadStartSize];
            long table = HeaderSize + (long)MaxApis * ApiSize + (long)_handleCount * HandleSize + _muteSize * 8L + (long)_lockCount * LockOwnerSize;
            _view.ReadArray(table, _starts, 0, _starts.Length);
            _startSeen ??= new uint[_threadCount];
            var entry = new byte[ThreadStartSize];
            for (int i = 0; i < _threadCount; i++)
            {
                uint seq = BitConverter.ToUInt32(_starts, i * ThreadStartSize);
                if (seq == 0 || (seq & 1) != 0 || seq == _startSeen[i])
                    continue; // empty, being written (read next time), or read already
                // The entry again, between two reads of its seq: the copy above may have caught a write halfway (its
                // seq was checked only in the copy).
                long at = table + (long)i * ThreadStartSize;
                uint before = _view.ReadUInt32(at);
                if (before == 0 || (before & 1) != 0)
                    continue;
                System.Threading.Thread.MemoryBarrier();
                _view.ReadArray(at, entry, 0, entry.Length);
                System.Threading.Thread.MemoryBarrier();
                if (_view.ReadUInt32(at) != before)
                    continue;
                _startSeen[i] = before;
                uint thread = BitConverter.ToUInt32(entry, 4), creator = BitConverter.ToUInt32(entry, 8);
                uint raw = BitConverter.ToUInt32(entry, 12);
                int count = (int)Math.Min(16, raw & 0xFFFF);
                bool loading = (raw & StartedLoading) != 0; // started in a DLL's initialization
                var frames = new ulong[count];
                for (int f = 0; f < count; f++)
                    frames[f] = BitConverter.ToUInt64(entry, 16 + f * 8);
                if (thread != 0 && creator != 0)
                    _creators[thread] = (creator, frames, loading); // a reused thread id: the latest start
            }
            return _creators;
        }

        byte[]? _muteTable;
        /// <summary>
        /// The functions the runtime muted by itself (called too often on a thread: it does not wait
        /// for the viewer), from its table: they are muted for the viewer too.
        /// </summary>
        public void ReadMuted()
        {
            _muteTable ??= new byte[_muteSize * 8];
            lock (_muted)
            {
                _view.ReadArray(MuteTableOffset, _muteTable, 0, _muteTable.Length);
                for (int i = 0; i < _muteSize; i++)
                    if (BitConverter.ToUInt64(_muteTable, i * 8) is ulong f && f != 0)
                        _muted.Add(f);
            }
        }

        /// <summary>
        /// Tells the runtime not to write events for these functions (called thousands of times per
        /// second: their events would overflow the rings). Their calls are still counted. Only adds:
        /// a function stays muted until the program ends.
        /// </summary>
        public void Mute(IEnumerable<ulong> functions)
        {
            if (!_writable)
                return;
            long table = MuteTableOffset;
            foreach (ulong f in functions)
            {
                lock (_muted)
                {
                    if (f == 0 || _muted.Count >= MutedMax || _muted.Contains(f))
                        continue;
                    // Same slot as lv::os_muted in lv_os.cpp. Muted here only once it is in the table:
                    // with its 16 places taken it was counted as muted, the runtime still wrote its
                    // events, and it was never tried again.
                    // A free place is taken with a compare-exchange: the runtime mutes too (lv::os_mute), and a function
                    // it had just put there was overwritten, its calls not recorded and never shown as muted.
                    // Another one there first: the next place.
                    int i = (int)((f * 0x9E3779B97F4A7C15UL) >> (64 - _muteBits));
                    for (int probe = 0; probe < 16; probe++, i = (i + 1) & (_muteSize - 1))
                    {
                        ulong m = _view.ReadUInt64(table + i * 8L);
                        if (m == 0)
                            m = CompareExchange(table + i * 8L, f, 0);
                        if (m == 0 || m == f)
                        {
                            _muted.Add(f);
                            break;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// All muted functions are unmuted (the program's table and the viewer's): the reset of a viewer that starts over
        /// decides again which calls are too hot to record, as at the program's start.
        /// </summary>
        public void ClearMuted()
        {
            if (!_writable)
                return;
            lock (_muted)
            {
                for (int i = 0; i < _muteSize; i++)
                    _view.Write(MuteTableOffset + i * 8L, 0UL);
                _muted.Clear();
                // The runtime counts its share of the table anew (OsHeader::mute_resets; ignored by older runtimes).
                _view.Write(44, _view.ReadUInt32(44) + 1);
            }
        }

        // The value at offset, replaced by value if it was comparand (atomic); returns what was there.
        unsafe ulong CompareExchange(long offset, ulong value, ulong comparand)
        {
            byte* p = null;
            var handle = _view.SafeMemoryMappedViewHandle;
            handle.AcquirePointer(ref p);
            try
            {
                return (ulong)System.Threading.Interlocked.CompareExchange(ref *(long*)(p + _view.PointerOffset + offset), (long)value, (long)comparand);
            }
            finally
            {
                handle.ReleasePointer();
            }
        }

        public void Dispose()
        {
            _process?.Dispose();
            _view.Dispose();
            _file.Dispose();
        }
    }
}
