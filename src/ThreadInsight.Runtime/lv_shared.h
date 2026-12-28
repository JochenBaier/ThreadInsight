// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// Layout of the shared memory blocks "Local\ThreadInsight_<pid>" and "Local\ThreadInsight_<pid>_events".
// The C# readers (src/ThreadInsight.Core/SharedBlock.cs) mirror these structs; keep
// them in sync.
#pragma once

#include <cstdint>

namespace lv
{
	constexpr uint32_t kMagic = 0x3157564C; // "LVW1"
	constexpr uint32_t kVersion = 6; // 2: Edge.last_object; 3: event recording; 4: ThreadSlot::pairs (table filled in order); 5: the hooks sleep until a viewer holds "Local\\ThreadInsight_<pid>_viewer"; 6: kWaitAllAbandoned (a viewer before reads 9 out of its range)
	// Threads with a slot at the same time (a slot is reused once its thread ended). A thread that
	// starts while all are taken is counted privately and not seen (Header::overflow_threads). The
	// block only reserves memory: a slot's header is committed when a thread first takes it, its table
	// as its pairs come. 4096: servers with a thread per connection (asio's blocking echo server under
	// 1200 connections had 689 threads without a slot at 512). Unused slots cost address space only.
	constexpr uint32_t kMaxThreads = 4096;
	// Caller/callee pairs per thread, at most (was 1 << 14: MariaDB's SQL threads dropped 2.1 million calls; 1 << 15:
	// Godot's main thread has 110,000 pairs in a game and 195,000 in the idle editor, 9.4 million calls were not counted). Only reserved: a thread's table is committed in steps as its pairs come (lv_runtime.cpp, find_edge),
	// so a thread with a few hundred pairs costs as before. 2^19 reserves 20 MB of address space per slot (80 GB for all).
	constexpr uint32_t kTableBits = 19;
	constexpr uint32_t kTableSize = 1u << kTableBits;
	constexpr uint32_t kEventRingSize = 1u << 18; // events per thread slot (power of two): 8 MB, committed as the thread records (was 1 << 16: a start burst at 1.7 M calls/s overflowed it)
	// A ring is committed in steps of this many events (64 KB) as its first lap is written: a thread
	// that records little (waits most of the time) does not take the whole 2 MB.
	constexpr uint32_t kRingCommitEvents = 1u << 11;
	static_assert(kEventRingSize / kRingCommitEvents <= 128, "ThreadSlot::events_failed_at has a bit for each");
	// A viewer waiting for the next program to start ("Attach to next new process") holds this event.
	// A program that starts while it exists records events from its first call (down to
	// kStartRecordDepth), so its start (a connect at a thread's start) is in the rings when the
	// viewer attaches a moment later and reads them from their beginning. A deeper call is recorded
	// with its callers when it is an OS call (or the viewer raised the depth): record_callers.
	constexpr const wchar_t* kWaitingViewerEvent = L"Local\\ThreadInsight_WaitingViewer";
	// 48 (was 16): a program that runs a few ms is over before the viewer sets the depth; at 16
	// the calls of a function 20 deep (under asio's frames) were never recorded.
	constexpr uint32_t kStartRecordDepth = 48;
	// Such a program then waits at its first call (its block made) until the viewer reads its rings:
	// the viewer sets "Local\ThreadInsight_<pid>_reading" (manual reset; it loads the program's symbols
	// first, so it can mute its hot code soon after the start); at most kWaitForViewerMs.
	// So long only a program the viewer has taken (it holds "Local\ThreadInsight_<pid>_viewer" from then on): one it does not
	// take (a second program started at the same time, one it did not see as new) goes on at once when the viewer says so
	// (the same event _reading), kViewerTakesMs after the viewer stopped waiting, or after kViewerLooksMs at the latest. It
	// stood still for the whole 30 s. What it recorded stays in its rings, if the viewer takes it later.
	constexpr uint32_t kWaitForViewerMs = 30000;
	constexpr uint32_t kViewerLooksMs = 5000; // the viewer looks for new programs every 300 ms
	constexpr uint32_t kViewerTakesMs = 2000; // an older viewer stops waiting before it says which one it takes

	// One caller -> callee pair. Only the owning thread writes it. A new pair is published by
	// writing callee last (release), so a reader that sees callee != 0 also sees caller.
	struct Edge // 40 bytes
	{
		uint64_t callee;      // return address of the callee's _penter call; 0 = free
		uint64_t caller;      // same for the caller; 0 = no hooked caller (thread root)
		uint64_t count;
		uint64_t ticks;       // rdtsc ticks spent in callee, including what it calls
		uint64_t last_object; // rcx of the last call: `this` for member functions
	};

	// A slot is reused by a new thread after its thread has ended. Its table is kept, so counts
	// only ever go up; thread_id is the current (or last) owner.
	struct ThreadSlot
	{
		uint32_t thread_id;    // 0 while the slot is free (its thread ended)
		uint32_t generation;   // counts the threads that had this slot: a new one starts with an empty table
		uint64_t dropped;      // calls whose pair did not fit into the table
		uint64_t events_written; // events written to this slot's ring so far (monotonic)
		// Pairs in table, one after the other (layout 4): a new pair is written at table[pairs], then
		// pairs is raised (release); the reader copies table[0, pairs). The runtime finds a pair with
		// a private hash index. Before, the table itself was the hash table: a thread's few hundred
		// pairs lay all over it, so nearly all its 640 KB took memory (an asio echo server with 1200
		// threads: 700 MB more than without hooks).
		uint32_t pairs;
		// 1 while a new thread takes the slot (its table is cleared, its generation raised): a
		// reader of the table (an ended thread's last counts) takes it only when 0 before and after.
		uint32_t taking;
		// The ring position where this generation's events begin (events_written when its thread took
		// the slot; written before generation is raised): earlier events are an older thread's, even
		// without a marker (recording was off when the thread came, or the marker not written yet).
		uint64_t generation_start;
		// Events not written: the ring's next pages could not be committed (out of memory). Counted as lost
		// by the reader; before, such an event was dropped without a trace. In what was padding (0 in an
		// older runtime: nothing failed).
		uint64_t events_failed;
		// Where they are missing: bit n: before the event at position n * kRingCommitEvents (only there is memory needed, in
		// the ring's first lap). Set before events_failed counts it. 0 with events_failed set: an older runtime (it was
		// padding), its reader puts the loss before the events it reads next.
		uint64_t events_failed_at[2];
		Edge table[kTableSize];
	};

	struct Header // 64 bytes
	{
		uint32_t magic;
		uint32_t version;
		uint32_t pid;
		uint32_t max_threads;
		uint32_t table_size;
		uint32_t thread_count;     // slots ever used; a slot is set up after this is incremented
		uint64_t tsc_per_second;
		uint32_t overflow_threads; // threads beyond max_threads (counted privately, not visible)
		uint32_t active_threads;   // threads currently owning a slot
		uint32_t record_events;    // set by the reader: 0 = off, n = write events of calls up to depth n
		uint32_t event_ring_size;
		uint64_t start_tsc;        // rdtsc when the block was created ...
		uint64_t start_filetime;   // ... and the wall clock at that moment (FILETIME, UTC)
	};

	// One call event in a thread's ring ("Local\ThreadInsight_<pid>_events": kMaxThreads rings of
	// kEventRingSize events, a ring is committed when its thread first records). The writer fills
	// an event and then increments ThreadSlot::events_written (release); a reader copies events
	// and afterwards checks events_written again to drop events that were overwritten meanwhile.
	struct Event // 32 bytes
	{
		uint64_t tsc;
		uint64_t function; // return address of the function's _penter call (as Edge::callee); 0: a new
		                   // thread took the slot here (object: the slot's generation, depth 0)
		uint64_t object;   // rcx at the function's entry (also in its exit event; a wait for one of several objects
		                   // that one of them ended: that one's handle)
		uint64_t depth_and_kind; // shadow stack depth of the call << 1 | 1 for exit; on an exit kExitFailed too:
		                         // a signal that failed (no wait was ended by it); on a wait's
		                         // exit how it ended: WaitResult << kWaitResultShift (an older viewer takes
		                         // the depth from the lower 32 bits and does not see it)
	};
	constexpr uint64_t kExitFailed = 1ull << 63;

	// How a wait ended, as its call returned it.
	enum WaitResult : uint64_t
	{
		kWaitNotKnown = 0,  // not a wait, or an older runtime
		kWaitSignalled = 1, // its object, or the one in Event::object
		kWaitTimeout = 2,
		kWaitApc = 3,       // APCs or completion routines ran in it
		kWaitFailed = 4,    // a bad handle, a port closed meanwhile
		kWaitAbandoned = 5, // the mutex is its now, as the thread that had it ended without releasing it
		kWaitAll = 6,       // all of several objects: the last one signalled ended it
		kWaitInput = 7,     // messages or input (MsgWaitForMultipleObjects)
		kWaitObject = 8,    // not the wait's end: another object of a wait for all of several (the first is the wait's own), an
		                    // exit one level deeper than the wait, right after its start: such a wait can last, and the viewer
		                    // keeps the signals on its objects. One without a timeout (0): before its exit, if it got them all (an older viewer has no call there: skipped)
		kWaitAllAbandoned = 9, // all of several objects, a mutex among them abandoned: all of them its (layout version 6)
	};
	constexpr int kWaitResultShift = 48;

	static_assert(sizeof(Edge) == 40);
	static_assert(sizeof(Header) == 64);
	static_assert(sizeof(Event) == 32);
	static_assert(sizeof(ThreadSlot) == 64 + kTableSize * sizeof(Edge));

	constexpr uint64_t kBlockSize = sizeof(Header) + uint64_t(kMaxThreads) * sizeof(ThreadSlot);
	constexpr uint64_t kEventsSize = uint64_t(kMaxThreads) * kEventRingSize * sizeof(Event);

	// OS calls ("Local\ThreadInsight_<pid>_os"). The runtime hooks I/O and wait functions of the OS in
	// the import tables of the program's modules. A hooked call is counted like a call of a hooked
	// function: an Edge from the current function to OsApi::address, with the handle (socket,
	// file, ...) as last_object; events likewise. The handle table names the handles.
	constexpr uint32_t kOsMagic = 0x3253564C; // "LVS2" ("LVS1": HandleInfo with a name of 112 characters, 256 bytes)
	constexpr uint32_t kMaxOsApis = 64;
	constexpr uint32_t kHandleTableSize = 1024; // power of two

	enum OsKind : uint32_t
	{
		kOsRead = 1,    // ReadFile, recv, WSARecv, recvfrom, WSARecvFrom
		kOsWrite = 2,   // WriteFile, send, WSASend, sendto, WSASendTo
		kOsOpen = 3,    // CreateFile
		kOsAccept = 4,  // accept, WSAAccept
		kOsConnect = 5, // connect
		kOsWait = 6,    // WaitForSingleObject, SleepConditionVariableSRW, WaitOnAddress, ...
		kOsSleep = 7,   // Sleep, SleepEx
		kOsPoll = 8,    // select, WSAPoll, GetQueuedCompletionStatus: waits for I/O
		kOsMessage = 9, // GetMessage, MsgWaitForMultipleObjects: waits for window messages
		kOsControl = 10, // DeviceIoControl
		kOsFlush = 11,  // FlushFileBuffers
		kOsSignal = 12, // SetEvent, WakeConditionVariable, PostMessage, ...: wakes a thread waiting on the object
		kOsLock = 13,   // EnterCriticalSection, AcquireSRWLock*: only recorded when the lock is taken (a wait)
		kOsStart = 14,  // CreateThread (also std::thread, _beginthreadex): starts a thread
		kOsApcRun = 15, // an APC queued with QueueUserAPC starts to run (object: the token its QueueUserAPC call had)
		kOsPoolRun = 16, // a Windows thread pool callback starts to run (object: the token its submit had; 0: none)
	};

	enum HandleKind : uint32_t
	{
		kHandleUnknown = 0,
		kHandleFile = 1,
		kHandlePipe = 2,
		kHandleSocket = 3,
		kHandleConsole = 4,
		kHandleDevice = 5, // serial ports and other character devices
		kHandleTimer = 6,  // a waitable timer, named when it is set ("timer every 50 ms")
		kHandleMutex = 7,  // a mutex, named when it is made or opened ("mutex", "mutex Global\\name"): its owner is told from the events
		kHandleClosed = 0x100, // flag: closed, its value may come back for something else (the name is still the last one's)
	};

	struct OsApi // 64 bytes
	{
		uint64_t address; // Edge::callee and Event::function of calls to it
		uint32_t kind;    // OsKind
		uint32_t flags;   // kOsApiThin (0: a runtime before it)
		char name[48];    // "WriteFile"
	};

	// The reader may mute this signal (kMuteTableSize): then its calls are counted, and only those that may have woken a
	// thread are still recorded, thinned out (lv::Thin in lv_os.h).
	constexpr uint32_t kOsApiThin = 1;

	// A handle the program used. Written under a sequence lock: seq is odd while the entry is
	// being written; a reader copies the entry and keeps it only if seq was even and unchanged.
	struct HandleInfo // 576 bytes
	{
		uint64_t handle;
		uint32_t kind;     // HandleKind, | kHandleClosed once closed
		uint32_t seq;
		uint32_t accepted; // socket from accept(): name is the client; local_port is the server port
		uint32_t local_port;
		wchar_t name[272]; // file path (the I/O panel's folders are made from it: whole up to MAX_PATH), "127.0.0.1:52501", "udp :5000", "console", ...
		// __rdtsc() when it was named: a closed handle's value comes back for another file or socket,
		// the calls before that are not its (0: a runtime before this field, the end of the name).
		uint64_t since;
	};

	struct OsHeader // 64 bytes
	{
		uint32_t magic;
		uint32_t api_count;
		uint32_t handle_table_size;
		uint32_t lock_table_size; // 0: a runtime without the lock owner table
		uint32_t thread_table_size; // 0: a runtime without the thread start table
		uint32_t mute_table_size; // 0: a runtime with 1024 entries
		uint32_t read_table_size; // 0: a runtime without the reader's positions (kReadTableSize)
		uint32_t hold_when_full;  // set by the reader: a full ring waits for it (see kReadTableSize)
		uint32_t name_log_size;   // 0: a runtime without the naming log (kNameLogSize)
		uint32_t name_log_written; // records written to the naming log so far
		// Set by the reader at every read (GetTickCount, never 0), after it wrote how far it read each slot (the read
		// table): the runtime takes those positions as current only while this is younger than kReaderAliveMs, and
		// mutes more when a thread's ring is far from read (lv_runtime.cpp, kPressureMuteCalls). 0: a reader that
		// does not publish them (older ones: reserved, 0).
		uint32_t reader_tick;
		// Raised by the reader each time it empties the mute table (a reset): the runtime's own share of the table
		// (kMuteTableSize / 4) is counted anew from then (it counted every function it ever muted: after resets it
		// muted nothing more although the table was empty).
		uint32_t mute_resets;
		uint32_t reserved[4];
	};

	// Who holds an SRW lock (exclusively), for the reader to name whom a thread waiting for it waits for. Entered on every
	// acquire, in the first free one of kLockPlaces places from the lock's own on (its address hashed), and cleared on release.
	// All of them other locks' that are held: in the first one, that lock then has no owner shown. (A critical section has its owner itself.)
	struct LockOwner // 16 bytes
	{
		uint64_t lock;
		uint32_t owner;    // thread id, 0: none known
		// Odd while another lock's place is taken over (lock and owner are written: a writer takes a free one with a
		// compare-exchange); the reader takes an entry only with the same even seq before and after (else read next time).
		// 0: an older runtime without it (was reserved).
		uint32_t seq;
	};
	constexpr uint32_t kLockTableSize = 4096; // power of two
	constexpr uint32_t kLockPlaces = 8;

	// Which thread started which (CreateThread), for the reader to connect a thread to the one that
	// started it, also when it attaches later. A ring: the oldest starts are overwritten.
	struct ThreadStart // 144 bytes
	{
		uint32_t seq;      // odd while written, 0: empty
		uint32_t thread;   // the thread started
		uint32_t creator;  // the thread that started it
		uint32_t frames;   // in frame; bit 31 (kStartedLoading): started while a module loaded
		uint64_t frame[16]; // the functions the creator was in, innermost first (where it started it)
	};
	constexpr uint32_t kThreadTableSize = 4096; // power of two
	// The creator held the loader lock: it started the thread in a DLL's initialization (DllMain, a
	// global object's constructor) while it loaded the DLL; the module loader started it, really.
	constexpr uint32_t kStartedLoading = 0x80000000u;

	static_assert(sizeof(OsApi) == 64);
	static_assert(sizeof(HandleInfo) == 576);
	static_assert(sizeof(OsHeader) == 64);
	static_assert(sizeof(LockOwner) == 16);
	static_assert(sizeof(ThreadStart) == 144);

	// Functions the reader does not want events of: called so often (thousands of times per second)
	// that their events would overflow the rings, and too small to matter for the story. Their
	// calls are still counted. Written by the reader: callee addresses, open addressing, 0 = free.
	// 8192 (was 1024: LevelDB's Debug build filled the 512 the reader uses while it filled its
	// database; its iterators, hot when it read, were then recorded: 18 million events lost a second).
	constexpr uint32_t kMuteTableSize = 32768; // power of two (was 8192: MariaDB wanted more than the 4096 the reader may use)
	constexpr uint32_t kMuteTableBits = 15;
	static_assert(kMuteTableSize == 1u << kMuteTableBits);

	// How far the reader has read each slot's ring (events, as ThreadSlot::events_written), written by
	// the reader. While it sets OsHeader::hold_when_full (at a program's start, until it mutes the hot
	// functions), a thread whose ring is full waits for it instead of overwriting the oldest event:
	// a start burst (spdlog's main: 125,000 events in 12 ms, the ring holds 65,536) is not lost. At most
	// kHoldWaitMs; a reader that did not read meanwhile (gone) ends the holding for good.
	constexpr uint32_t kReadTableSize = kMaxThreads;
	constexpr uint32_t kHoldWaitMs = 100;
	// The reader's positions are current while OsHeader::reader_tick is younger than this.
	constexpr uint32_t kReaderAliveMs = 1000;

	// Every naming of a handle and every close of a named one, in order (a ring of HandleInfo: a close
	// has kHandleClosed and the close's time as since). The handle table has only the latest name of
	// a value; a socket opened and closed between two looks of the reader (mail_loop connects every
	// round, the values come back for the other side) was named after the value's earlier socket.
	constexpr uint32_t kNameLogSize = 4096; // power of two

	constexpr uint64_t kOsBlockSize = sizeof(OsHeader) + kMaxOsApis * sizeof(OsApi) + kHandleTableSize * sizeof(HandleInfo)
		+ kMuteTableSize * sizeof(uint64_t) + kLockTableSize * sizeof(LockOwner) + kThreadTableSize * sizeof(ThreadStart)
		+ kReadTableSize * sizeof(uint64_t) + kNameLogSize * sizeof(HandleInfo);
}
