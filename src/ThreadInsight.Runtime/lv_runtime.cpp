// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// ThreadInsight hook runtime as a DLL. Must be compiled WITHOUT /Gh /GH.
// All hooked modules of a process (EXE and DLLs) import _penter/_pexit from this one DLL, so
// they share one shadow stack per thread. Counts live in the shared memory block
// "Local\ThreadInsight_<pid>" (layout: lv_shared.h), which the reader polls. When a thread ends,
// its slot goes back to a free list and the next new thread continues counting in it.
// While the reader sets Header::record_events, every call is also written as an enter and an
// exit event to the thread's ring in "Local\ThreadInsight_<pid>_events" (for the story view).
// OS calls (I/O, waits) are hooked in the import tables (lv_os.cpp) and counted like calls.
//
// The hooks sleep while no viewer wants the program (lv_awake 0): _penter and _pexit only return
// (lv_hooks.asm), a hooked program runs at nearly its speed without hooks. A viewer attached
// holds the event "Local\ThreadInsight_<pid>_viewer"; a watcher thread looks for it five times a
// second and wakes the hooks (and puts them to sleep when it is gone). A thread woken up rebuilds
// its shadow stack from its real stack at its next hooked call (rebuild): the functions it is in
// were entered while nothing counted.

#include "lv_shared.h"
#include "lv_os.h"

#include <windows.h>
#include <intrin.h>

extern "C" unsigned long _tls_index; // the C runtime's: this module's slot in a thread's TLS array


#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>

// Tests only (a build with /DLV_FAULT_INJECTION, never the shipped runtime): allocations that fail on purpose, to test
// what the runtime does without memory. LV_FAIL_ALLOC="state:5,offsets:3,slot:2,ring:7": every 5th thread state,
// every 3rd private part of a slot, ... fails. "pairs": a step of a thread's table, "index": a bigger index, "stack": more of
// a thread's shadow stack.
#ifdef LV_FAULT_INJECTION
namespace
{
	bool lv_fail(const char* kind)
	{
		static std::atomic<uint32_t> counts[7];
		static const char* const kinds[7] = { "state", "offsets", "slot", "ring", "pairs", "index", "stack" };
		char spec[128] = {};
		if (!GetEnvironmentVariableA("LV_FAIL_ALLOC", spec, sizeof(spec)))
			return false;
		for (int k = 0; k < 7; ++k)
			if (std::strcmp(kind, kinds[k]) == 0)
				if (const char* at = std::strstr(spec, kinds[k]))
				{
					const unsigned every = static_cast<unsigned>(std::strtoul(at + std::strlen(kinds[k]) + 1, nullptr, 10));
					if (every == 0 || (counts[k].fetch_add(1) + 1) % every != 0)
						return false;
					SetLastError(ERROR_COMMITMENT_LIMIT); // as VirtualAlloc does
					return true;
				}
		return false;
	}
}
#define LV_FAIL(kind) lv_fail(kind)
#else
#define LV_FAIL(kind) false
#endif

extern "C" void _penter(); // lv_hooks.asm
// While a viewer wants the program (lv_hooks.asm reads it at every hooked call).
extern "C" volatile uint8_t lv_awake = 0;
// Also read by the hooks' fast paths in lv_hooks.asm, so by these names: the thread state's TEB slot
// (g_state_slot), the wake-ups (g_wake_gen), the block (g_header).
extern "C"
{
	DWORD lv_state_slot = 64;
	std::atomic<uint32_t> lv_wake_gen{ 0 };
	lv::Header* lv_header = nullptr;
	// The vector registers the hooks save (lv_hooks.asm), set before they are awake: 0 XMM, 1 YMM, 2 ZMM.
	uint8_t lv_vector_level = 0;
}

namespace
{
	constexpr unsigned kMaxDepth = 4096;
	constexpr unsigned kMaxProbes = 64;

	struct Frame
	{
		uint64_t entry_sp; // sp at the function's first instruction (points to its return address)
		const void* fn;
		lv::Edge* edge;
		uint64_t start;
		uint64_t object; // rcx at entry, repeated in the exit event
		uint64_t ret;    // what was at entry_sp then: its return address (left_behind)
		bool recorded;   // its enter event was written, so its exit event is written too
		bool deep;       // not recorded for its depth (recording on): see record_callers
	};

	constexpr int kPrivateSlot = -1;

	// A slot's private part: what finds and grows its pairs. Kept with the slot when another thread takes it: the shared
	// table's committed pages cannot be decommitted (a SEC_RESERVE section), the offsets' stay committed with them. Only
	// the slot's thread uses it.
	struct SlotPairs
	{
		uint64_t* offsets;  // the entry offset per pair, as slot->table: kTableSize reserved, [0, committed) committed
		uint32_t* index;    // the hash index (find_edge): 1 << index_bits places, committed whole
		uint32_t index_bits;
		uint32_t committed; // pairs whose Edge (shared) and entry offset (here) are committed
		uint32_t wait;      // after an allocation failed: so many tries are skipped (no memory: not at every new pair)
	};

	// Private per-thread state; only the pair table is in shared memory.
	// A function called too often is muted by the runtime itself, at once: the reader tells it from
	// the call counts, 50 ms later at best, and a thread's start-up code fills its ring (65,536
	// events) in 2 ms (lateburst: 12 million events, 1.4-2 million lost until the reader muted).
	// Per thread: the calls of a function in the current window of 2^27 ticks (30-70 ms), in a
	// table without chains (another function in its place starts anew). kSelfMuteCalls in a window:
	// about 20,000 calls a second, ten times what the reader mutes at. Not a function that makes OS
	// calls (a wait in a loop: its waits would lose their caller), as the reader's rule.
	struct Hot
	{
		const void* fn;
		uint32_t window;
		uint32_t count;
	};
	// Also many functions under that each (300 start-up functions, 10,000 calls a second each: 6
	// million events a second together): once the thread made kBurstCalls recorded calls in a window
	// (half a ring of events in 30-70 ms), a function with kBurstMuteCalls calls in that window (about
	// 1,500 a second: what the reader mutes at).
	constexpr unsigned kHotBits = 10, kSelfMuteCalls = 1024, kHotWindowShift = 27, kBurstCalls = 16384, kBurstMuteCalls = 64;
	// A burst through more functions than the small table has places (wideburst: 4,096 in turn) pushed
	// the counts out of it, none reached kBurstMuteCalls, and 503,410 events were lost before the reader muted them.
	// A thread that bursts (kBurstCalls in a window, or its ring a quarter unread) gets a table of kBigHotBits places
	// with kBigHotProbes probes (a free place or one of another window is taken; else the last probed). Made only for
	// such threads: 128 KB each (1,200 quiet threads would need 150 MB).
	constexpr unsigned kBigHotBits = 13, kBigHotProbes = 4;
	// Under pressure: the reader has not read half of the thread's ring (it publishes how far it read, and that it
	// is reading: OsHeader::reader_tick), looked at every kPressureCheckEvents events. Then a function with
	// kPressureMuteCalls calls in the window is muted, before the ring overflows; until less than a quarter is
	// unread. The program never waits for it (the policy: docs/GUIDE.md, Known limits). Not while the
	// reader holds the program at its start: a full ring waits then, nothing is lost (lv::os_unread is 0).
	constexpr unsigned kPressureMuteCalls = 8, kPressureCheckEvents = 256;
	// Signals (lv::Thin): 16,384 in a window are about 300,000 a second on one thread.
	constexpr unsigned kSignalMuteCalls = 16384, kSignalPressureMuteCalls = 512;

	constexpr unsigned kThinPlaces = 8;
	constexpr uint64_t kThinTicks = 1 << 18; // about 0.1 ms

	struct ThreadState
	{
		unsigned depth;
		unsigned overflow; // calls deeper than kMaxDepth, not on the shadow stack
		// The outermost of them: its entry sp. All lie below it; a call or exit above it means an exception
		// unwound them without their exit hooks (the count is stale then).
		uint64_t overflow_sp;
		int slot_index;   // kPrivateSlot: not in shared memory (more than kMaxThreads threads)
		uint32_t wake_gen; // the wake-up its shadow stack belongs to (g_wake_gen)
		lv::ThreadSlot* slot;
		uint64_t* entry_offset; // per pair, same index as slot->table (pairs->offsets)
		uint32_t* index;        // hash of caller and callee -> pair number + 1 (0: free) (pairs->index)
		uint32_t index_bits;    // (pairs->index_bits)
		// Frames of stack committed: kStartFrames, more as the thread goes deeper (grow_stack), up to
		// kMaxDepth. All 4,096 committed made 213 KB a thread; 256 threads that mostly wait took 61 MB.
		unsigned stack_frames;
		SlotPairs* pairs;       // the slot's private part: g_slot_pairs, or own_pairs for a private slot
		SlotPairs own_pairs;
		lv::Event* ring;        // this slot's event ring, once committed
		lv::Edge dropped;
		// The calls per function in the window (kHotBits): made at the thread's first recorded call, else null (16 KB
		// in every thread before, also in one that is never recorded).
		Hot* hot;
		Hot* big_hot;              // made when the thread bursts (kBigHotBits), else null
		bool big_hot_failed;       // no memory for it: not tried again
		bool pressure;             // the reader is far behind on this thread's ring (kPressureMuteCalls)
		bool hot_failed;           // no memory for hot: the thread mutes nothing itself
		uint32_t hot_window;       // the window the thread's recorded calls are counted in
		uint32_t hot_window_calls;
		uint32_t stack_wait;       // after more of the stack could not be committed: so many tries are skipped
		// Muted signals (lv::Thin): when one was last recorded, per object (hashed, kThinPlaces).
		uint64_t thin_last[kThinPlaces];
		Frame stack[kMaxDepth];    // last: [0, stack_frames) committed
	};
	constexpr unsigned kStartFrames = 128;
	// The hooks' fast paths (lv_hooks.asm) read these at these places: kept in step there (TS_*, FR_*, ED_*).
	static_assert(offsetof(ThreadState, depth) == 0 && offsetof(ThreadState, overflow) == 4 &&
		offsetof(ThreadState, wake_gen) == 20 && offsetof(ThreadState, slot) == 24 && offsetof(ThreadState, entry_offset) == 32 &&
		offsetof(ThreadState, index) == 40 && offsetof(ThreadState, index_bits) == 48 && offsetof(ThreadState, stack_frames) == 52 &&
		offsetof(ThreadState, stack) == 240);
	static_assert(sizeof(Frame) == 56 && offsetof(Frame, entry_sp) == 0 && offsetof(Frame, fn) == 8 && offsetof(Frame, edge) == 16 &&
		offsetof(Frame, start) == 24 && offsetof(Frame, object) == 32 && offsetof(Frame, ret) == 40 && offsetof(Frame, recorded) == 48 && offsetof(Frame, deep) == 49);
	static_assert(sizeof(lv::Edge) == 40 && offsetof(lv::Edge, callee) == 0 && offsetof(lv::Edge, caller) == 8 &&
		offsetof(lv::Edge, count) == 16 && offsetof(lv::Edge, ticks) == 24 && offsetof(lv::Edge, last_object) == 32);
	static_assert(offsetof(lv::ThreadSlot, table) == 64 && offsetof(lv::Header, record_events) == 40);

	inline Hot& hot_of(ThreadState* s, const void* fn)
	{
		return s->hot[(reinterpret_cast<uint64_t>(fn) * 0x9E3779B97F4A7C15ull) >> (64 - kHotBits)];
	}

	// Functions that called the OS (on any thread): never muted by the runtime (a wait in a loop: its waits would lose
	// their caller). Process-wide, as muting is, and apart from the counts (kept in a count's place, it was pushed out
	// with it). No free place among a function's: it is taken for one that calls the OS, as are all whose
	// places are taken (it cannot tell; places are never freed, so one not entered finds them taken ever after).
	constexpr unsigned kOsCallerBits = 14, kOsCallerProbes = 16;
	uint64_t g_os_callers[1u << kOsCallerBits];

	inline unsigned os_caller_place(const void* fn)
	{
		return static_cast<unsigned>((reinterpret_cast<uint64_t>(fn) * 0x9E3779B97F4A7C15ull) >> (64 - kOsCallerBits));
	}

	void mark_os_caller(const void* fn)
	{
		const uint64_t f = reinterpret_cast<uint64_t>(fn);
		unsigned i = os_caller_place(fn);
		for (unsigned probe = 0; probe < kOsCallerProbes; ++probe, i = (i + 1) & ((1u << kOsCallerBits) - 1))
		{
			uint64_t m = std::atomic_ref<uint64_t>(g_os_callers[i]).load(std::memory_order_relaxed);
			if (m == f)
				return;
			if (!m && (std::atomic_ref<uint64_t>(g_os_callers[i]).compare_exchange_strong(m, f, std::memory_order_relaxed) || m == f))
				return;
		}
	}

	bool calls_os(const void* fn)
	{
		const uint64_t f = reinterpret_cast<uint64_t>(fn);
		unsigned i = os_caller_place(fn);
		for (unsigned probe = 0; probe < kOsCallerProbes; ++probe, i = (i + 1) & ((1u << kOsCallerBits) - 1))
		{
			const uint64_t m = std::atomic_ref<uint64_t>(g_os_callers[i]).load(std::memory_order_relaxed);
			if (m == f)
				return true;
			if (!m)
				return false;
		}
		return true;
	}

	void make_big_hot(ThreadState* s)
	{
		if (s->big_hot || s->big_hot_failed)
			return;
		const lv::KeepsError keeps;
		s->big_hot = static_cast<Hot*>(VirtualAlloc(nullptr, sizeof(Hot) << kBigHotBits, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
		s->big_hot_failed = !s->big_hot;
	}

	// fn's count in the big table: its place, else a free one or one of another window among the probes, else the
	// last probed (its count starts anew).
	inline Hot& big_hot_of(ThreadState* s, const void* fn, uint32_t window)
	{
		constexpr unsigned mask = (1u << kBigHotBits) - 1;
		unsigned i = static_cast<unsigned>((reinterpret_cast<uint64_t>(fn) * 0x9E3779B97F4A7C15ull) >> (64 - kBigHotBits));
		Hot* other = nullptr;
		for (unsigned probe = 0; probe < kBigHotProbes; ++probe, i = (i + 1) & mask)
		{
			Hot& h = s->big_hot[i];
			if (h.fn == fn)
				return h;
			if (!other && (!h.fn || h.window != window))
				other = &h;
		}
		return other ? *other : s->big_hot[(i - 1) & mask];
	}

	// Whether the thread's ring is still far from read, asked again before a function is muted for it: pressure is
	// looked at every kPressureCheckEvents events, and muting may stop them (a thread idle since, a reader that caught
	// up or went away kept it).
	bool still_pressed(ThreadState* s)
	{
		s->pressure = s->slot_index != kPrivateSlot &&
			lv::os_unread(s->slot_index, std::atomic_ref<uint64_t>(s->slot->events_written).load(std::memory_order_relaxed)) > lv::kEventRingSize / 4;
		return s->pressure;
	}

	// fn's calls in this window on this thread, with this one; null: not counted (no memory).
	inline Hot* count_hot(ThreadState* s, const void* fn, uint64_t tsc)
	{
		const uint32_t window = static_cast<uint32_t>(tsc >> kHotWindowShift);
		if (s->hot_window != window)
		{
			s->hot_window = window;
			s->hot_window_calls = 0;
		}
		if (++s->hot_window_calls == kBurstCalls)
			make_big_hot(s);
		if (!s->big_hot && !s->hot)
		{
			if (s->hot_failed)
				return nullptr;
			const lv::KeepsError keeps;
			s->hot = static_cast<Hot*>(VirtualAlloc(nullptr, sizeof(Hot) << kHotBits, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
			s->hot_failed = !s->hot;
			if (!s->hot)
				return nullptr;
		}
		Hot& h = s->big_hot ? big_hot_of(s, fn, window) : hot_of(s, fn);
		if (h.fn != fn || h.window != window)
		{
			h.fn = fn;
			h.window = window;
			h.count = 0;
		}
		++h.count;
		return &h;
	}

	// Whether a signal (lv::Thin) is made so often that its events would push out the others (kSignalMuteCalls), or the
	// reader is far behind and it is one of those who write the most. Later than a function: its events say who woke whom.
	inline bool signal_too_hot(ThreadState* s, const void* api, uint64_t tsc)
	{
		const Hot* h = count_hot(s, api, tsc);
		return h && (h->count >= kSignalMuteCalls || s->pressure && h->count >= kSignalPressureMuteCalls && still_pressed(s));
	}

	// Whether fn was called often enough in this window on this thread to be muted (see Hot, kBigHotBits,
	// kPressureMuteCalls).
	inline bool too_hot(ThreadState* s, const void* fn, uint64_t tsc)
	{
		Hot* counted = count_hot(s, fn, tsc);
		if (!counted || counted->count == 1)
			return false;
		Hot& h = *counted;
		const bool hot = h.count >= kSelfMuteCalls || h.count >= kBurstMuteCalls && s->hot_window_calls >= kBurstCalls ||
			s->pressure && h.count >= kPressureMuteCalls && still_pressed(s);
		if (!hot)
			return false;
		if (calls_os(fn)) // asked only then; its count starts anew (not asked at every call from now on)
		{
			h.count = 0;
			return false;
		}
		return true;
	}

	// Counts the wake-ups: a thread whose state was made in another one rebuilds its shadow stack.
	constexpr std::atomic<uint32_t>& g_wake_gen = lv_wake_gen;
	constexpr uint32_t kRebuild = 0xFFFFFFFFu; // a thread state made after a wake-up: rebuilt at once
	// A pair whose entry offset is not known yet (a frame rebuilt from the stack: computed at its next real call).
	constexpr uint64_t kUnknownOffset = ~0ull;

	thread_local ThreadState* t_state;
	// The same pointer in a slot of the thread's TEB (TlsAlloc, one of the first 64: TEB.TlsSlots), for the hooks: one
	// read (gs:[0x1480 + 8 * slot]) instead of the C runtime's way to t_state (the TLS array, the module's index, the
	// variable), and no tls_ready (the TEB lives as long as the thread). Null: no state yet, or the thread ends (the slow
	// path, as before). kNoFastSlot: no such slot (all 64 taken): the hooks take t_state.
	constexpr DWORD kNoFastSlot = 64;
	constexpr DWORD& g_state_slot = lv_state_slot;

	inline ThreadState* fast_state()
	{
		return g_state_slot < kNoFastSlot ? reinterpret_cast<ThreadState*>(__readgsqword(0x1480 + g_state_slot * 8)) : nullptr;
	}

	void set_state(ThreadState* s)
	{
		t_state = s;
		if (g_state_slot < kNoFastSlot)
			TlsSetValue(g_state_slot, s);
	}
	// The thread was told it ends (DLL_THREAD_DETACH). Hooked code it still runs then (destructors of
	// thread_local objects, other DLLs' detach code) must not take a new slot: nothing would free it,
	// and the dead thread would stay in the reader's tree, its id soon another thread's.
	thread_local bool t_ended;
	// The wake-up (g_wake_gen) at which a thread without state was found in no hooked function (see adopt).
	thread_local uint32_t t_looked;

	// Whether the thread still has this module's thread_local variables. At the very end of a thread, after Windows
	// freed its thread-local storage (its TLS array is null then), hooked calls may still come: ASan's thread-exit
	// handling makes them through the patched C/C++ runtime; reading t_state there crashed the program in os_enter
	// (burst and shortthreads under ASan). Then the hooks do nothing. Two loads (what the access to
	// t_state reads anyway) and a branch.
	inline bool tls_ready()
	{
		const auto array = reinterpret_cast<void* const*>(__readgsqword(0x58)); // TEB.ThreadLocalStoragePointer
		return array && array[_tls_index];
	}
	constexpr lv::Header*& g_header = lv_header;
	// The blocks' sections. The program maps only the parts it uses: the header, a slot when a thread first
	// takes it (its own view, kept), a slot's ring when its thread first records. A view of a whole section (80 GB of
	// slots, 32 GB of rings, reserved) charged its page tables at once: 224 MB of commit in every hooked program, also
	// one no viewer ever looks at. The viewer maps them whole; the layout is the same.
	HANDLE g_block_section;
	HANDLE g_events_section; // null: no rings
	lv::ThreadSlot* g_slots[lv::kMaxThreads];
	lv::Event* g_rings[lv::kMaxThreads];

	// Part [offset, offset + size) of a section as a view of its own: from the 64 KB boundary below it (where a view may
	// begin). The address of offset in it; null: no room for the view.
	void* map_part(HANDLE section, uint64_t offset, uint64_t size)
	{
		const lv::KeepsError keeps;
		const uint64_t begin = offset & ~uint64_t(0xFFFF);
		auto view = static_cast<BYTE*>(MapViewOfFile(section, FILE_MAP_ALL_ACCESS, static_cast<DWORD>(begin >> 32),
			static_cast<DWORD>(begin), static_cast<SIZE_T>(offset - begin + size)));
		return view ? view + (offset - begin) : nullptr;
	}

	// A slot of the block, mapped when it is first used (under g_slot_lock: by the thread that takes it).
	lv::ThreadSlot* slot_view(int index)
	{
		if (!g_slots[index])
			g_slots[index] = static_cast<lv::ThreadSlot*>(map_part(g_block_section, sizeof(lv::Header) + uint64_t(index) * sizeof(lv::ThreadSlot), sizeof(lv::ThreadSlot)));
		return g_slots[index];
	}

	// A slot's ring, mapped when its thread first records (only the slot's thread maps it; a later one finds it here).
	lv::Event* ring_view(int index)
	{
		if (!g_rings[index] && g_events_section)
			g_rings[index] = static_cast<lv::Event*>(map_part(g_events_section, uint64_t(index) * lv::kEventRingSize * sizeof(lv::Event), lv::kEventRingSize * sizeof(lv::Event)));
		return g_rings[index];
	}
	INIT_ONCE g_init = INIT_ONCE_STATIC_INIT;

	// Slots of ended threads, reused by new threads. A reused slot keeps its table entries, so
	// the entry offsets (private, per pair) stay with the slot too.
	SRWLOCK g_slot_lock = SRWLOCK_INIT;
	// A queue: the slot free the longest goes first, so the reader has read an ended thread's last
	// events and its pairs (its kind) before another thread takes the slot. Taken last-in first-out,
	// a server's short threads (5-20 ms) went through one slot several times between two reads,
	// and 100 of 922 were not seen.
	// A freed slot rests kSlotRestMs before it is taken again (a never used one is taken meanwhile,
	// while there are any): the reader reads every 50-100 ms and analyses about every second, and
	// short threads one after the other still went through one slot between two of its reads (their
	// threads in between could not be told apart).
	constexpr ULONGLONG kSlotRestMs = 2000;
	int g_free_slots[lv::kMaxThreads];
	ULONGLONG g_free_since[lv::kMaxThreads]; // per queue place: when its slot was freed
	unsigned g_free_head, g_free_count;
	SlotPairs g_slot_pairs[lv::kMaxThreads];

	// A thread's pairs grow on demand (Godot's main thread has 195,000; a fixed table that big, committed for
	// every thread, would cost 14 MB a thread, 10 GB for a server's 689 threads). The shared table and the entry offsets
	// are committed kPairsStep pairs at a time (40 KB + 8 KB; the first time kFirstPairsStep). The hash index has at least twice as many places as the
	// thread has pairs: at most half full, a pair is found within kMaxProbes (with as many places as pairs, a nearly full
	// index had no free place within kMaxProbes for new pairs, and calls were dropped before the table was full: MariaDB,
	// 11 to 20 at its start). It starts with 512 places (2 KB) and is built anew twice as big when half full.
	constexpr uint32_t kPairsStep = 1024;
	static_assert(lv::kTableSize % kPairsStep == 0);
	// The first step smaller, and the index's first size: most threads have a few dozen pairs (one that waits
	// for connections: 30), and took 40 + 8 + 16 KB for them.
	constexpr uint32_t kFirstPairsStep = 128;
	static_assert(kPairsStep % kFirstPairsStep == 0);
	constexpr uint32_t kIndexStartBits = 9;
	constexpr uint32_t kIndexMaxBits = lv::kTableBits + 1;
	// After an allocation failed: the tries skipped before the next one.
	constexpr uint32_t kRetryWait = 4096;

	uint32_t* allocate_index(uint32_t bits)
	{
		const lv::KeepsError keeps;
		if (LV_FAIL("index"))
			return nullptr;
		return static_cast<uint32_t*>(VirtualAlloc(nullptr, sizeof(uint32_t) << bits, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
	}

	// A slot's private part, new: its entry offsets reserved (committed in steps), a small index.
	bool allocate_pairs(SlotPairs& p)
	{
		p = {};
		if (LV_FAIL("offsets"))
			return false;
		p.offsets = static_cast<uint64_t*>(VirtualAlloc(nullptr, sizeof(uint64_t) * lv::kTableSize, MEM_RESERVE, PAGE_READWRITE));
		p.index = p.offsets ? allocate_index(kIndexStartBits) : nullptr;
		if (!p.index)
		{
			if (p.offsets)
				VirtualFree(p.offsets, 0, MEM_RELEASE);
			p = {};
			return false;
		}
		p.index_bits = kIndexStartBits;
		return true;
	}

	void free_pairs(SlotPairs& p)
	{
		if (p.index)
			VirtualFree(p.index, 0, MEM_RELEASE);
		if (p.offsets)
			VirtualFree(p.offsets, 0, MEM_RELEASE);
		p = {};
	}

	void use_pairs(ThreadState* s, SlotPairs* p)
	{
		s->pairs = p;
		s->entry_offset = p->offsets;
		s->index = p->index;
		s->index_bits = p->index_bits;
	}

	// The clock and the TSC at one moment: the TSC read before and after the clock, the pair taken whose reads lay closest
	// (a thread switch between them makes a pair useless).
	uint64_t tsc_at(LARGE_INTEGER& qpc)
	{
		uint64_t best = ~0ull, tsc = 0;
		for (int i = 0; i < 8; ++i)
		{
			LARGE_INTEGER q;
			const uint64_t before = __rdtsc();
			QueryPerformanceCounter(&q);
			const uint64_t after = __rdtsc();
			if (after - before < best)
			{
				best = after - before;
				tsc = before + (after - before) / 2;
				qpc = q;
			}
		}
		return tsc;
	}

	// TSC ticks a second, from two moments at least 20 ms apart. The thread sleeps between them: it busy-waited the
	// 20 ms before, in every hooked program at its start, also one no viewer ever looks at.
	uint64_t measure_tsc_per_second()
	{
		LARGE_INTEGER freq, q0, q1;
		QueryPerformanceFrequency(&freq);
		const uint64_t t0 = tsc_at(q0);
		Sleep(20);
		uint64_t t1 = tsc_at(q1);
		while (q1.QuadPart - q0.QuadPart < freq.QuadPart / 50) // a Sleep that came back early
		{
			Sleep(1);
			t1 = tsc_at(q1);
		}
		return static_cast<uint64_t>((t1 - t0) * double(freq.QuadPart) / double(q1.QuadPart - q0.QuadPart));
	}

	bool event_exists(const wchar_t* name)
	{
		HANDLE event = OpenEventW(SYNCHRONIZE, FALSE, name);
		if (event)
			CloseHandle(event);
		return event != nullptr;
	}

	// A viewer waited for the next program when this one started: stands still until the viewer reads the rings (reading
	// is set), but no longer than this program can be the one it takes (see kWaitForViewerMs).
	void wait_for_viewer(HANDLE reading)
	{
		wchar_t taken_name[64];
		swprintf_s(taken_name, L"Local\\ThreadInsight_%lu_viewer", GetCurrentProcessId());
		const ULONGLONG start = GetTickCount64();
		ULONGLONG looking = start; // the viewer was last seen waiting for a program
		bool taken = false;
		while (WaitForSingleObject(reading, 50) == WAIT_TIMEOUT)
		{
			const ULONGLONG now = GetTickCount64();
			if (now - start >= lv::kWaitForViewerMs)
				return;
			if (event_exists(taken_name))
			{
				taken = true;
				continue;
			}
			if (taken || now - start >= lv::kViewerLooksMs)
				return; // it has gone again, or never took this program
			if (event_exists(lv::kWaitingViewerEvent))
				looking = now;
			else if (now - looking >= lv::kViewerTakesMs)
				return; // it took another one, or ended
		}
	}

	BOOL CALLBACK create_block(PINIT_ONCE, PVOID, PVOID*)
	{
		// A viewer waits for the next program: asked first. The viewer takes a program once its block
		// is there and stops waiting; asked after the block was made (and the clock measured, 20 ms),
		// the answer was often no (the viewer had taken it already), and the start was not recorded.
		const bool viewer_waits = event_exists(lv::kWaitingViewerEvent);
		wchar_t name[64];
		swprintf_s(name, L"Local\\ThreadInsight_%lu", GetCurrentProcessId());
		HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE | SEC_RESERVE,
			static_cast<DWORD>(lv::kBlockSize >> 32), static_cast<DWORD>(lv::kBlockSize), name);
		void* view = mapping ? map_part(mapping, 0, sizeof(lv::Header)) : nullptr;
		if (view && !VirtualAlloc(view, sizeof(lv::Header), MEM_COMMIT, PAGE_READWRITE))
			view = nullptr;
		if (!view)
			return TRUE; // no block: threads count into private memory only
		g_block_section = mapping;

		swprintf_s(name, L"Local\\ThreadInsight_%lu_events", GetCurrentProcessId());
		g_events_section = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE | SEC_RESERVE,
			static_cast<DWORD>(lv::kEventsSize >> 32), static_cast<DWORD>(lv::kEventsSize), name);

		auto h = static_cast<lv::Header*>(view);
		h->version = lv::kVersion;
		h->pid = GetCurrentProcessId();
		h->max_threads = lv::kMaxThreads;
		h->table_size = lv::kTableSize;
		h->event_ring_size = lv::kEventRingSize;
		h->tsc_per_second = measure_tsc_per_second();
		FILETIME now;
		GetSystemTimeAsFileTime(&now);
		h->start_tsc = __rdtsc();
		h->start_filetime = (uint64_t(now.dwHighDateTime) << 32) | now.dwLowDateTime;
		// A viewer waits for this program: record from the first call (see kWaitingViewerEvent).
		HANDLE reading = nullptr;
		if (viewer_waits)
		{
			if (g_events_section)
			{
				h->record_events = lv::kStartRecordDepth;
				swprintf_s(name, L"Local\\ThreadInsight_%lu_reading", GetCurrentProcessId());
				reading = CreateEventW(nullptr, TRUE, FALSE, name);
			}
		}
		std::atomic_ref<uint32_t>(h->magic).store(lv::kMagic, std::memory_order_release);
		// ... and wait here (the block is there now: the viewer finds it) until it reads the rings, so
		// nothing of the start is lost before it does. The other threads that call a hooked function
		// meanwhile wait in InitOnceExecuteOnce.
		if (reading)
		{
			wait_for_viewer(reading);
			CloseHandle(reading);
		}
		g_header = h; // the mapping handle stays open for the life of the process
		return TRUE;
	}

	// create_block has returned and InitOnceExecuteOnce with it (g_header is set a moment before).
	std::atomic<bool> g_block_made{ false };

	void allocate_slot(ThreadState* s)
	{
		InitOnceExecuteOnce(&g_init, create_block, nullptr, nullptr);
		g_block_made = true;
		if (g_header)
		{
			int index = kPrivateSlot;
			AcquireSRWLockExclusive(&g_slot_lock);
			const bool fresh_left = g_header->thread_count < lv::kMaxThreads;
			if (g_free_count && (!fresh_left || GetTickCount64() - g_free_since[g_free_head] >= kSlotRestMs))
			{
				index = g_free_slots[g_free_head];
				g_free_head = (g_free_head + 1) % lv::kMaxThreads;
				--g_free_count;
			}
			else if (fresh_left && slot_view(static_cast<int>(g_header->thread_count)) &&
				VirtualAlloc(slot_view(static_cast<int>(g_header->thread_count)), offsetof(lv::ThreadSlot, table), MEM_COMMIT, PAGE_READWRITE))
			{
				// A slot never used: its header is committed now, before the reader may read it (its table as its pairs
				// come: find_edge). Its private part too; no memory for that: not taken (its offsets were used
				// unchecked: the program crashed).
				const int fresh = static_cast<int>(g_header->thread_count);
				if (allocate_pairs(g_slot_pairs[fresh]))
				{
					index = fresh;
					std::atomic_ref<uint32_t>(g_header->thread_count).store(index + 1, std::memory_order_release);
				}
			}
			if (index == kPrivateSlot && g_free_count) // no memory for a new one: a resting one after all
			{
				index = g_free_slots[g_free_head];
				g_free_head = (g_free_head + 1) % lv::kMaxThreads;
				--g_free_count;
			}
			ReleaseSRWLockExclusive(&g_slot_lock);

			if (index != kPrivateSlot)
			{
				// A slot an ended thread had: its pairs are that thread's, not this one's (the reader
				// names a thread after its calls). The events ring goes on; the reader sees the new
				// generation and forgets the old thread's state.
				lv::ThreadSlot& slot = *g_slots[index]; // mapped when it was first taken
				std::atomic_ref<uint32_t>(slot.taking).store(1, std::memory_order_seq_cst); // before any of it changes
				if (std::atomic_ref<uint32_t>(slot.generation).load(std::memory_order_relaxed) != 0)
				{
					// Only the pairs the old thread had (a memset of all made every page take memory).
					memset(slot.table, 0, sizeof(lv::Edge) * slot.pairs);
					memset(g_slot_pairs[index].index, 0, sizeof(uint32_t) << g_slot_pairs[index].index_bits);
					g_slot_pairs[index].wait = 0;
					slot.pairs = 0;
					slot.dropped = 0;
				}
				// The thread id too while taking is 1: a reader that sees taking 0 sees the new generation
				// with its thread (it saw the new generation with thread id 0 and took the new thread
				// for ended before it began).
				std::atomic_ref<uint32_t>(slot.thread_id).store(GetCurrentThreadId(), std::memory_order_release);
				std::atomic_ref<uint64_t>(slot.generation_start).store(
					std::atomic_ref<uint64_t>(slot.events_written).load(std::memory_order_relaxed), std::memory_order_release);
				std::atomic_ref<uint32_t>(slot.generation).fetch_add(1, std::memory_order_release);
				std::atomic_ref<uint32_t>(slot.taking).store(0, std::memory_order_release);
				std::atomic_ref<uint32_t>(g_header->active_threads).fetch_add(1);
				s->slot_index = index;
				s->slot = &slot;
				use_pairs(s, &g_slot_pairs[index]);
				return;
			}
			std::atomic_ref<uint32_t>(g_header->overflow_threads).fetch_add(1);
		}
		s->slot_index = kPrivateSlot;
		// Reserved, its header committed; its table as its pairs come (find_edge), as a shared slot's.
		auto own = LV_FAIL("slot") ? nullptr : static_cast<lv::ThreadSlot*>(
			VirtualAlloc(nullptr, sizeof(lv::ThreadSlot), MEM_RESERVE, PAGE_READWRITE));
		if (own && !VirtualAlloc(own, offsetof(lv::ThreadSlot, table), MEM_COMMIT, PAGE_READWRITE))
		{
			VirtualFree(own, 0, MEM_RELEASE);
			own = nullptr;
		}
		if (own && !allocate_pairs(s->own_pairs))
		{
			VirtualFree(own, 0, MEM_RELEASE);
			own = nullptr;
		}
		s->slot = own;
		if (!s->slot)
			return; // no memory: the thread is not recorded (create_state)
		s->slot->thread_id = GetCurrentThreadId();
		use_pairs(s, &s->own_pairs);
	}

	void record(ThreadState* s, uint64_t tsc, const void* fn, uint64_t object, uint64_t depth_and_kind);
	uint32_t record_depth();

	// The thread's state, or null without memory for it: then the thread is not recorded at all (as an ended one: its
	// hooks return at once), counted with the threads not seen. Unchecked, a failed allocation crashed the program.
	// ntdll's RtlDllShutdownInProgress: the process ends, its other threads are gone. Null: not known.
	BOOLEAN(NTAPI* g_process_ends)();

	ThreadState* create_state()
	{
		const lv::KeepsError keeps;
		// The first hooked call comes from a DLL's destructors, and the thread that was making the block was ended with the
		// others: InitOnceExecuteOnce would wait for it for ever, the program never ended.
		if (!g_block_made && g_process_ends && g_process_ends())
			return nullptr;
		auto s = LV_FAIL("state") ? nullptr : static_cast<ThreadState*>(
			VirtualAlloc(nullptr, sizeof(ThreadState), MEM_RESERVE, PAGE_READWRITE));
		if (s && !VirtualAlloc(s, offsetof(ThreadState, stack) + sizeof(Frame) * kStartFrames, MEM_COMMIT, PAGE_READWRITE))
		{
			VirtualFree(s, 0, MEM_RELEASE);
			s = nullptr;
		}
		if (s)
			s->stack_frames = kStartFrames;
		// Awake from the program's start (a viewer waited for it): nothing ran unseen. After a
		// wake-up the thread may be in functions entered while the hooks slept. Read before the slot is
		// taken: taking the first one creates the block and waits there for the viewer, which may wake
		// the hooks meanwhile (read after, the program's first thread rebuilt its stack as if woken).
		const uint32_t gen = g_wake_gen.load(std::memory_order_acquire);
		bool counted = false; // with the threads not seen (allocate_slot counts one without a shared slot)
		if (s)
		{
			allocate_slot(s);
			if (!s->slot)
			{
				counted = s->slot_index == kPrivateSlot;
				VirtualFree(s, 0, MEM_RELEASE);
				s = nullptr;
			}
		}
		if (!s)
		{
			t_ended = true;
			if (g_header && !counted)
				std::atomic_ref<uint32_t>(g_header->overflow_threads).fetch_add(1);
			return nullptr;
		}
		s->wake_gen = gen == 0 ? 0 : kRebuild;
		set_state(s);
		// A slot an ended thread had: a marker in its ring (function 0, object: the generation), so
		// the reader does not give the ended thread's last events to this one, or this one's first
		// to the ended thread's kind, when it reads both at once.
		if (s->slot_index != kPrivateSlot && s->slot->generation > 1 && record_depth())
			record(s, __rdtsc(), nullptr, s->slot->generation, 0);
		return s;
	}

	// Called for every thread that ends normally (not for TerminateThread).
	void release_state()
	{
		if (!tls_ready())
			return;
		t_ended = true; // hooked calls after this are not recorded (also of a thread that had none before)
		ThreadState* s = t_state;
		if (!s)
			return;
		set_state(nullptr);
		if (s->slot_index == kPrivateSlot)
		{
			free_pairs(s->own_pairs);
			VirtualFree(s->slot, 0, MEM_RELEASE);
		}
		else
		{
			std::atomic_ref<uint32_t>(g_header->active_threads).fetch_sub(1);
			std::atomic_ref<uint32_t>(s->slot->thread_id).store(0, std::memory_order_release); // ended: the reader drops the thread
			AcquireSRWLockExclusive(&g_slot_lock);
			const unsigned place = (g_free_head + g_free_count++) % lv::kMaxThreads;
			g_free_slots[place] = s->slot_index;
			g_free_since[place] = GetTickCount64();
			ReleaseSRWLockExclusive(&g_slot_lock);
		}
		if (s->big_hot)
			VirtualFree(s->big_hot, 0, MEM_RELEASE);
		if (s->hot)
			VirtualFree(s->hot, 0, MEM_RELEASE);
		VirtualFree(s, 0, MEM_RELEASE);
	}

	// The distance between a function's sp at _penter and its entry sp depends on its prolog,
	// so it is fixed per function. The unwinder computes it from the function's unwind info.
	// The function's callee-saved registers at its hook call (the stub in lv_hooks.asm fills it, in this order).
	struct FrameRegs
	{
		uint64_t rbx, rbp, rsi, rdi, r12, r13, r14, r15;
	};

	// The entry offset of a function whose return address cannot be found (no unwind info: assembler code): it counts as
	// entered at its hook call, and one byte above it, where no return address is: nothing is read there (left_behind).
	// Not 0: that is a small function's without a frame, whose return address is right there.
	constexpr uint64_t kNoReturnAddress = 1;

	uint64_t compute_entry_offset(const void* fn, void* hook_sp, const FrameRegs* regs)
	{
		DWORD64 image_base = 0;
		PRUNTIME_FUNCTION entry = RtlLookupFunctionEntry(reinterpret_cast<DWORD64>(fn), &image_base, nullptr);
		if (!entry)
			return kNoReturnAddress;
		CONTEXT ctx = {};
		ctx.Rip = reinterpret_cast<DWORD64>(fn);
		ctx.Rsp = reinterpret_cast<DWORD64>(hook_sp);
		// All of them: the unwind info names the frame register (any callee-saved one: r13 in code built with
		// AddressSanitizer) and the saved ones it restores are read from the frame by it. With rbp only, a function
		// with another frame register unwound from a frame at 0 and the program crashed in RtlVirtualUnwind.
		ctx.Rbx = regs->rbx;
		ctx.Rbp = regs->rbp;
		ctx.Rsi = regs->rsi;
		ctx.Rdi = regs->rdi;
		ctx.R12 = regs->r12;
		ctx.R13 = regs->r13;
		ctx.R14 = regs->r14;
		ctx.R15 = regs->r15;
		void* handler_data = nullptr;
		DWORD64 establisher = 0;
		// A net, not the fix: a frame the unwinder cannot read (code that does not follow its unwind info) must not
		// end the program; its offset is then not known, as for a function without unwind info.
		__try
		{
			RtlVirtualUnwind(UNW_FLAG_NHANDLER, image_base, ctx.Rip, entry, &ctx, &handler_data, &establisher, nullptr);
		}
		__except (EXCEPTION_EXECUTE_HANDLER)
		{
			return kNoReturnAddress;
		}
		// ctx.Rsp is now the caller's sp after return. Not above the hook's, or (on the thread's own stack) beyond its end: the
		// unwind info does not say how this code is called, and there is no return address to read.
		const DWORD64 sp = reinterpret_cast<DWORD64>(hook_sp);
		const NT_TIB* tib = reinterpret_cast<const NT_TIB*>(NtCurrentTeb());
		const DWORD64 base = reinterpret_cast<DWORD64>(tib->StackBase);
		if (ctx.Rsp < sp + 8 || ctx.Rsp & 7 || sp < base && sp >= reinterpret_cast<DWORD64>(tib->StackLimit) && ctx.Rsp > base)
			return kNoReturnAddress;
		return ctx.Rsp - 8 - sp;
	}

	// Events are written for calls up to this depth (0 = recording off). The reader keeps the
	// depth small: the story only needs the levels around the threads' wait calls.
	uint32_t record_depth()
	{
		return g_header ? *static_cast<volatile uint32_t*>(&g_header->record_events) : 0;
	}

	// The ring's next pages (kRingCommitEvents), from event i on. False: no memory for them.
	__declspec(noinline) bool commit_ring(ThreadState* s, uint64_t i)
	{
		const lv::KeepsError keeps; // in the program's own functions too: a failure is tried again at each event
		return !LV_FAIL("ring") && VirtualAlloc(s->ring + i, sizeof(lv::Event) * lv::kRingCommitEvents, MEM_COMMIT, PAGE_READWRITE);
	}

	void record(ThreadState* s, uint64_t tsc, const void* fn, uint64_t object, uint64_t depth_and_kind)
	{
		if (!s->ring)
		{
			if (s->slot_index == kPrivateSlot || !g_events_section)
				return;
			s->ring = ring_view(s->slot_index);
			if (!s->ring)
			{
				// No room for its view: not written, counted as an event the ring had no memory for.
				const uint64_t i = s->slot->events_written;
				if (i < lv::kEventRingSize)
				{
					const uint64_t step = i / lv::kRingCommitEvents;
					std::atomic_ref<uint64_t>(s->slot->events_failed_at[step / 64]).fetch_or(1ull << (step % 64), std::memory_order_release);
				}
				std::atomic_ref<uint64_t>(s->slot->events_failed).fetch_add(1, std::memory_order_release);
				return;
			}
		}
		uint64_t i = s->slot->events_written;
		// The ring's first lap (events_written only grows, also for a reused slot): its next 64 KB
		// are committed when the first event lands in them, before the event is published.
		if (i < lv::kEventRingSize && (i & (lv::kRingCommitEvents - 1)) == 0 && !commit_ring(s, i))
		{
			// Not written: counted, the reader adds it to the slot's lost events (it was dropped without a trace), at this place.
			const uint64_t step = i / lv::kRingCommitEvents;
			std::atomic_ref<uint64_t>(s->slot->events_failed_at[step / 64]).fetch_or(1ull << (step % 64), std::memory_order_release);
			std::atomic_ref<uint64_t>(s->slot->events_failed).fetch_add(1, std::memory_order_release);
			return;
		}
		if (i + 1 >= lv::kEventRingSize && lv::os_holding()) // (nearly) full: at the start the reader may want it read first
			lv::os_wait_for_reader(s->slot_index, i);
		// How far behind the reader is (kPressureMuteCalls): under pressure from half a ring unread down to a quarter.
		// A quarter unread already makes the big count table (counting from then on, before it is needed).
		if ((i & (kPressureCheckEvents - 1)) == 0)
		{
			const uint64_t unread = lv::os_unread(s->slot_index, i);
			if (unread > lv::kEventRingSize / 4)
				make_big_hot(s);
			s->pressure = s->pressure ? unread > lv::kEventRingSize / 4 : unread > lv::kEventRingSize / 2;
		}
		lv::Event& e = s->ring[i & (lv::kEventRingSize - 1)];
		e.tsc = tsc;
		e.function = reinterpret_cast<uint64_t>(fn);
		e.object = object;
		e.depth_and_kind = depth_and_kind;
		std::atomic_ref<uint64_t>(s->slot->events_written).store(i + 1, std::memory_order_release);
	}

	// The callers of a call recorded now that were not recorded for their depth: started deeper
	// than the reader's depth then (at a program's start it records to depth 16 until it sets its
	// own; an OS call is recorded at any depth, the reader may raise its depth). Their enters now,
	// with their starts, outermost first: the reader gets the call's real path. It guessed it from
	// where the call was made elsewhere (asio's write completion got a read handler's path to its
	// SetEvent, frames of no calls: x0). Nothing of theirs was written yet: every recorded event in
	// them comes through here first. Muted callers (too hot) and ones started before recording stay
	// unrecorded (the reader knows their callers from before or guesses them). caller: the index of
	// the call's caller on the stack.
	void record_callers(ThreadState* s, unsigned caller)
	{
		unsigned i = caller + 1;
		while (i > 0 && !s->stack[i - 1].recorded)
			--i;
		for (; i <= caller; ++i)
		{
			Frame& c = s->stack[i];
			if (!c.deep)
				continue;
			c.deep = false;
			if (lv::os_muted(c.fn)) // asked here, not for each deep call
				continue;
			c.recorded = true;
			record(s, c.start, c.fn, c.object, uint64_t(i + 1) << 1);
		}
	}

	struct Lookup
	{
		lv::Edge* edge;
		uint64_t entry_offset;
	};

	inline uint64_t pair_hash(uint64_t caller, uint64_t callee)
	{
		return (caller * 0x9E3779B97F4A7C15ull ^ callee) * 0xC2B2AE3D27D4EB4Full;
	}

	// The index built anew with 1 << bits places from the thread's pairs, table[0, pairs). false: a pair found no place
	// within kMaxProbes.
	bool fill_index(uint32_t* index, uint32_t bits, const lv::Edge* table, uint32_t pairs)
	{
		const unsigned mask = (1u << bits) - 1;
		for (uint32_t n = 0; n < pairs; ++n)
		{
			unsigned i = static_cast<unsigned>(pair_hash(table[n].caller, table[n].callee) >> (64 - bits));
			unsigned probe = 0;
			for (; probe < kMaxProbes && index[i]; ++probe)
				i = (i + 1) & mask;
			if (probe == kMaxProbes)
				return false;
			index[i] = n + 1;
		}
		return true;
	}

	// A bigger index (twice the places, more if the pairs did not fit), switched to when whole: only this thread uses
	// it. false: no memory, or already the biggest; the old one stays.
	bool grow_index(ThreadState* s)
	{
		SlotPairs& p = *s->pairs;
		for (uint32_t bits = p.index_bits + 1; bits <= kIndexMaxBits; ++bits)
		{
			uint32_t* index = allocate_index(bits);
			if (!index)
				return false;
			if (fill_index(index, bits, s->slot->table, s->slot->pairs))
			{
				VirtualFree(p.index, 0, MEM_RELEASE);
				p.index = index;
				p.index_bits = bits;
				s->index = index;
				s->index_bits = bits;
				return true;
			}
			VirtualFree(index, 0, MEM_RELEASE);
		}
		return false;
	}

	enum class Room
	{
		None,     // no room for a new pair: the call is counted as dropped
		Ok,       // pair n may be written at the free place found
		NewIndex, // the index was built anew: look for the place again
	};

	// Room for the thread's new pair n: its Edge and entry offset committed, and the index at most half full with it
	// (or, crowded: no free place within kMaxProbes, a bigger one). Rare (a step of kPairsStep pairs, a doubling of the
	// index), so not inlined into the hooks. After an allocation failed, the next kRetryWait tries are skipped.
	__declspec(noinline) Room make_room(ThreadState* s, uint32_t n, bool crowded)
	{
		SlotPairs& p = *s->pairs;
		if (n >= lv::kTableSize)
			return Room::None;
		if (n >= p.committed)
		{
			if (p.wait)
			{
				--p.wait;
				return Room::None;
			}
			const uint32_t upto = n < kFirstPairsStep ? kFirstPairsStep : (n / kPairsStep + 1) * kPairsStep;
			const lv::KeepsError keeps;
			// Edges are 40 bytes and the table does not start at a page: the pages an edge lies on are committed with it.
			if (LV_FAIL("pairs") ||
				!VirtualAlloc(s->slot->table + p.committed, sizeof(lv::Edge) * (upto - p.committed), MEM_COMMIT, PAGE_READWRITE) ||
				!VirtualAlloc(p.offsets + p.committed, sizeof(uint64_t) * (upto - p.committed), MEM_COMMIT, PAGE_READWRITE))
			{
				p.wait = kRetryWait;
				return Room::None;
			}
			p.committed = upto;
		}
		const bool half = (uint64_t(n) + 1) * 2 > (uint64_t(1) << p.index_bits);
		if ((half || crowded) && p.index_bits < kIndexMaxBits)
		{
			if (p.wait)
				--p.wait;
			else if (grow_index(s))
				return Room::NewIndex;
			else
				p.wait = kRetryWait;
		}
		// Not bigger: written into the old index while it has a free place (a crowded one has none).
		return crowded ? Room::None : Room::Ok;
	}

	// Frames an exception (or longjmp) left whose calls are over, though a call now is made deeper on the stack than they
	// were: from the function that caught it, through code without hooks (a callback) or below its _alloca. By their place
	// alone they look like callers. But where a call's return address was, the next call from the same function wrote its
	// own. True: they are off the shadow stack now. from: the first frame looked at.
	// Only the stack the thread is on is read, from here up: another fiber's can be freed or in use by another thread.
	// A program that switches stacks without telling Windows (the TEB): nothing is read.
	bool left_behind(ThreadState* s, unsigned from = 0)
	{
		const NT_TIB* tib = reinterpret_cast<const NT_TIB*>(NtCurrentTeb());
		const uint64_t base = reinterpret_cast<uint64_t>(tib->StackBase);
		const uint64_t here = reinterpret_cast<uint64_t>(_AddressOfReturnAddress());
		if (here >= base || here < reinterpret_cast<uint64_t>(tib->StackLimit))
			return false;
		for (unsigned i = from; i < s->depth; ++i)
		{
			const Frame& f = s->stack[i];
			if (!(f.entry_sp & 7) && f.entry_sp > here && f.entry_sp < base && *reinterpret_cast<const uint64_t*>(f.entry_sp) != f.ret)
			{
				s->depth = i;
				return true;
			}
		}
		return false;
	}

	// The same before a call's caller is looked up, for the frames on top (a recursion of thousands of calls: not all of them at
	// each call; all are looked at for a new pair). For new pairs only, a pair that also calls each other in the usual way
	// got the calls of a library that had caught what the caller threw. The fast path in lv_hooks.asm looks at the top one.
	inline void drop_left_behind(ThreadState* s)
	{
		constexpr unsigned kLooked = 4; // 16: 5 ns more a call
		while (left_behind(s, s->depth > kLooked ? s->depth - kLooked : 0))
			;
	}

	// os: callee is an OS function (no unwind info needed, its entry sp is given). rebuilt: a frame
	// rebuilt from the stack (no hook sp: the entry offset of a new pair is computed at its next call).
	// No edge, only the entry offset: a new pair whose caller, the frame on top, an exception left behind (see lv_on_enter).
	// Made all the same, the pair stayed without a call: a row "x0" in a function that never calls this one.
	inline Lookup find_edge(ThreadState* s, const void* caller, const void* callee, void* hook_sp, const FrameRegs* regs, bool os = false, bool rebuilt = false)
	{
		const uint64_t ce = reinterpret_cast<uint64_t>(callee);
		const uint64_t cr = reinterpret_cast<uint64_t>(caller);
		const uint64_t h = pair_hash(cr, ce);
		lv::Edge* table = s->slot->table;
		unsigned bits, i;
	again:
		bits = s->index_bits;
		i = static_cast<unsigned>(h >> (64 - bits));
		// The index (private) is the hash table; the pairs fill the shared table in order, so a thread's pairs take only
		// as many pages as they need.
		for (unsigned probe = 0; probe < kMaxProbes; ++probe, i = (i + 1) & ((1u << bits) - 1))
		{
			const unsigned v = s->index[i];
			if (v)
			{
				lv::Edge& e = table[v - 1];
				if (e.callee == ce && e.caller == cr)
				{
					if (s->entry_offset[v - 1] == kUnknownOffset && !os && !rebuilt)
						s->entry_offset[v - 1] = compute_entry_offset(callee, hook_sp, regs);
					return { &e, s->entry_offset[v - 1] };
				}
				continue;
			}
			uint64_t offset = os ? 0 : kUnknownOffset;
			if (!os && !rebuilt)
			{
				offset = compute_entry_offset(callee, hook_sp, regs);
				if (s->depth && s->stack[s->depth - 1].entry_sp <= reinterpret_cast<uint64_t>(hook_sp) + offset)
					return { nullptr, offset };
			}
			if (!rebuilt && left_behind(s))
				return { nullptr, offset };
			const uint32_t n = s->slot->pairs;
			if (n >= s->pairs->committed || (uint64_t(n) + 1) * 2 > (uint64_t(1) << bits))
			{
				const Room room = make_room(s, n, false);
				if (room == Room::None)
					goto drop;
				if (room == Room::NewIndex)
					goto again;
			}
			lv::Edge& e = table[n];
			s->entry_offset[n] = offset;
			e.caller = cr;
			e.callee = ce;
			s->index[i] = n + 1;
			std::atomic_ref<uint32_t>(s->slot->pairs).store(n + 1, std::memory_order_release); // publish
			return { &e, s->entry_offset[n] };
		}
		// No free place within kMaxProbes: a bigger index, if it can be.
		if (make_room(s, s->slot->pairs, true) == Room::NewIndex)
			goto again;
	drop:
		return { &s->dropped, os || rebuilt ? 0 : compute_entry_offset(callee, hook_sp, regs) };
	}

	// More of the thread's stack committed: twice as many frames, or to (at most kMaxDepth). false: none more (all of it, or
	// no memory: then the next kRetryWait tries are skipped).
	__declspec(noinline) bool grow_stack(ThreadState* s, unsigned to = 0)
	{
		if (s->stack_frames >= kMaxDepth)
			return false;
		if (s->stack_wait)
		{
			--s->stack_wait;
			return false;
		}
		const unsigned want = to ? to : (s->stack_frames * 2 < kMaxDepth ? s->stack_frames * 2 : kMaxDepth);
		const lv::KeepsError keeps;
		if (LV_FAIL("stack") || !VirtualAlloc(s->stack + s->stack_frames, sizeof(Frame) * (want - s->stack_frames), MEM_COMMIT, PAGE_READWRITE))
		{
			s->stack_wait = kRetryWait;
			return false;
		}
		s->stack_frames = want;
		return true;
	}

	// Room on the stack for one more frame. Not grown while calls overflow it: their exits would pop real frames once
	// there is room (an overflow ends when its calls return, or when an exception unwound them: depth below the room).
	inline bool frame_room(ThreadState* s)
	{
		return s->depth < s->stack_frames || !s->overflow && grow_stack(s);
	}

	// No room because more of the stack could not be committed (not kMaxDepth): the calls made meanwhile are counted as
	// calls not counted (ThreadSlot::dropped, the viewer shows them), not under the frame on top, which is not their
	// caller.
	inline bool short_of_stack(const ThreadState* s)
	{
		return s->stack_frames < kMaxDepth;
	}

	// The pair's edge if it is at its first place in the index with its entry offset known (nearly every call), else null:
	// find_edge then. Inlined into the hooks: find_edge is a call with eight registers saved and its result in memory.
	inline lv::Edge* find_edge_fast(ThreadState* s, const void* caller, const void* callee, uint64_t& entry_offset)
	{
		const uint64_t ce = reinterpret_cast<uint64_t>(callee);
		const uint64_t cr = reinterpret_cast<uint64_t>(caller);
		const unsigned v = s->index[static_cast<unsigned>(pair_hash(cr, ce) >> (64 - s->index_bits))];
		if (!v)
			return nullptr;
		lv::Edge& e = s->slot->table[v - 1];
		if (e.callee != ce || e.caller != cr)
			return nullptr;
		entry_offset = s->entry_offset[v - 1];
		return entry_offset != kUnknownOffset ? &e : nullptr;
	}

	// ---- Waking up

	// A loaded module's memory (none: code that is in no module).
	struct Image
	{
		const BYTE* begin = nullptr;
		const BYTE* end = nullptr;
		explicit Image(const void* inside)
		{
			void* base = nullptr;
			if (!RtlPcToFileHeader(const_cast<void*>(inside), &base))
				return;
			begin = static_cast<const BYTE*>(base);
			end = begin + reinterpret_cast<const IMAGE_NT_HEADERS*>(begin + static_cast<const IMAGE_DOS_HEADER*>(base)->e_lfanew)->OptionalHeader.SizeOfImage;
		}
		bool has(const BYTE* p) const { return p >= begin && p + 8 <= end; } // an instruction, or an address
	};

	// Where a call goes: through incremental linking's jumps and import thunks to the function. Read only in the modules
	// where these are: the caller's own, and the runtime (what looked like a call can lead anywhere, see rebuild).
	const BYTE* call_target(const BYTE* t, const Image& own, const Image& runtime)
	{
		for (int i = 0; i < 4 && (own.has(t) || runtime.has(t)); ++i)
		{
			if (t[0] == 0xE9) // jmp rel32 (incremental linking)
				t = t + 5 + *reinterpret_cast<const int32_t*>(t + 1);
			else if (const BYTE* slot = t + 6 + *reinterpret_cast<const int32_t*>(t + 2); t[0] == 0xFF && t[1] == 0x25 && (own.has(slot) || runtime.has(slot)))
				t = *reinterpret_cast<const BYTE* const*>(slot); // jmp [rip+rel32] (an import thunk)
			else
				break;
		}
		return t;
	}

	// A hooked function's id (the return address of its _penter call: Edge::callee), if the function
	// that starts at begin calls _penter in its first bytes (compiled with /Gh) and rip is past that call.
	const void* penter_site(const BYTE* begin, uint64_t rip, const Image& runtime)
	{
		const Image own(begin);
		const BYTE* penter = call_target(reinterpret_cast<const BYTE*>(&_penter), runtime, runtime);
		for (const BYTE* p = begin; p < begin + 160 && reinterpret_cast<uint64_t>(p) < rip; ++p)
		{
			const BYTE* site = nullptr;
			const BYTE* target = nullptr;
			if (p[0] == 0xE8) // call rel32
			{
				site = p + 5;
				target = call_target(site + *reinterpret_cast<const int32_t*>(p + 1), own, runtime);
			}
			else if (p[0] == 0xFF && p[1] == 0x15) // call [rip+rel32] (the import, without a thunk)
			{
				site = p + 6;
				if (const BYTE* slot = site + *reinterpret_cast<const int32_t*>(p + 2); own.has(slot))
					target = call_target(*reinterpret_cast<const BYTE* const*>(slot), own, runtime);
			}
			if (target == penter)
				return reinterpret_cast<uint64_t>(site) <= rip ? site : nullptr;
		}
		return nullptr;
	}

	// The shadow stack anew from the thread's real stack: the hooked functions it is in, outermost
	// first, entered "now" (when, it does not know). skip: the function whose _penter is running
	// (it is pushed by lv_on_enter itself). Their enter events are written when a recorded call is
	// made in them (they are "deep", see record_callers): the reader gets the thread's real path.
	// at: the hook's own time, taken before (0: now). An exit's: the frame it pops started no later than it ends (its time
	// was the exit's minus a later start, almost 2^64 ticks).
	// The walk itself: the hooked functions on the stack, innermost first, at most max of them.
	unsigned walk(Frame* out, unsigned max, const void* skip, uint64_t now)
	{
		CONTEXT ctx;
		RtlCaptureContext(&ctx);
		volatile unsigned n = 0;
		bool skipped = skip == nullptr;
		// penter_site reads the code byte by byte, not instruction by instruction: a 0xE8 inside another instruction is taken
		// for a call. Its "target" was read wherever it was: no memory ended the walk (an access violation in the check after
		// Reset), and where that byte is in a hook itself (hook_Sleep), the thread had no callers at all and
		// its calls were not recorded. Now only in the modules; what still can't be read ends the walk.
		const Image runtime(&_penter);
		__try
		{
		for (unsigned guard = 0; guard < 2 * kMaxDepth && n < max && ctx.Rip; ++guard)
		{
			DWORD64 base = 0;
			PRUNTIME_FUNCTION entry = RtlLookupFunctionEntry(ctx.Rip, &base, nullptr);
			if (!entry)
				break; // code without unwind info: the walk ends (the thread's start is reached)
			// A function in parts (a chained entry): its start is the first part's.
			PRUNTIME_FUNCTION primary = entry;
			for (int i = 0; i < 8; ++i)
			{
				const BYTE* info = reinterpret_cast<const BYTE*>(base + primary->UnwindData);
				if (!((info[0] >> 3) & UNW_FLAG_CHAININFO))
					break;
				const unsigned codes = (info[2] + 1u) & ~1u;
				primary = reinterpret_cast<PRUNTIME_FUNCTION>(const_cast<BYTE*>(info) + 4 + codes * 2);
			}
			const void* site = penter_site(reinterpret_cast<const BYTE*>(base + primary->BeginAddress), ctx.Rip, runtime);
			const DWORD64 rsp = ctx.Rsp;
			void* handler = nullptr;
			DWORD64 establisher = 0;
			RtlVirtualUnwind(UNW_FLAG_NHANDLER, base, ctx.Rip, entry, &ctx, &handler, &establisher, nullptr);
			if (site)
			{
				if (!skipped && site == skip)
					skipped = true;
				else
				{
					Frame& f = out[n++];
					f.entry_sp = ctx.Rsp - 8; // after its return the caller's sp is one above its entry sp
					f.fn = site;
					f.edge = nullptr;
					f.start = now;
					f.object = 0;
					f.ret = ctx.Rip;
					f.recorded = false;
					f.deep = true;
				}
			}
			// No progress: a broken stack. Only the stack pointer tells: in a recursion the caller's return address is the
			// same as its callee's, and the walk ended at the second level (after a late attach the thread's outer frames
			// were missing, their calls counted under the thread's root).
			if (ctx.Rsp <= rsp)
				break;
		}
		}
		__except (EXCEPTION_EXECUTE_HANDLER)
		{
		}
		return n;
	}

	void rebuild(ThreadState* s, const void* skip, uint64_t at = 0)
	{
		s->depth = 0;
		s->overflow = 0;
		s->wake_gen = g_wake_gen.load(std::memory_order_acquire);
		// Outermost first, with their pairs.
		const uint64_t now = at ? at : __rdtsc();
		unsigned count = walk(s->stack, s->stack_frames, skip, now);
		if (count == s->stack_frames && short_of_stack(s)) // perhaps deeper than the stack committed so far
		{
			s->stack_wait = 0; // tried now, a wake-up is rare
			if (grow_stack(s, kMaxDepth))
				count = walk(s->stack, s->stack_frames, skip, now);
			else
				++s->slot->dropped; // its outer frames are missing: the outermost kept one is taken for its root
		}
		for (unsigned i = 0, j = count; i + 1 < j; ++i, --j)
		{
			Frame t = s->stack[i];
			s->stack[i] = s->stack[j - 1];
			s->stack[j - 1] = t;
		}
		for (unsigned i = 0; i < count; ++i)
		{
			s->stack[i].edge = find_edge(s, i ? s->stack[i - 1].fn : nullptr, s->stack[i].fn, nullptr, nullptr, false, true).edge;
			if (s->stack[i].edge == &s->dropped)
				++s->slot->dropped;
		}
		s->depth = count;
	}

	// A thread without state at an OS call: its functions ran while the hooks slept, and since they woke it has made only
	// OS calls (a thread that only waits was never seen). It gets its state if a hooked function is on
	// its stack, looked for once per wake-up: threads of the OS or of libraries that never call one get none.
	__declspec(noinline) ThreadState* adopt()
	{
		const uint32_t gen = g_wake_gen.load(std::memory_order_acquire);
		if (t_ended || gen == 0 || t_looked == gen)
			return nullptr;
		Frame first;
		if (!walk(&first, 1, nullptr, 0))
		{
			t_looked = gen;
			return nullptr;
		}
		return create_state();
	}

	// The thread's shadow stack belongs to another wake-up (or none): made anew.
	inline void check_awake(ThreadState* s, const void* skip, uint64_t at = 0)
	{
		if (s->wake_gen != g_wake_gen.load(std::memory_order_acquire))
			rebuild(s, skip, at);
	}

	// What the CPU and Windows have (asked directly: IsProcessorFeaturePresent does not know AVX on older Windows 10).
	uint8_t vector_level()
	{
		int r[4];
		__cpuid(r, 0);
		const int leaves = r[0];
		__cpuid(r, 1);
		constexpr int osxsave = 1 << 27, avx = 1 << 28;
		if ((r[2] & (osxsave | avx)) != (osxsave | avx) || (_xgetbv(0) & 0x6) != 0x6)
			return 0;
		if (leaves < 0xD || (_xgetbv(0) & 0xE6) != 0xE6)
			return 1;
		__cpuidex(r, 7, 0);
		const bool avx512 = (r[1] & 1 << 16) != 0;
		__cpuidex(r, 0xD, 1);
		return avx512 && (r[0] & 1 << 2) ? 2 : 1; // bit 2: xgetbv says which registers are in use (each CPU with AVX-512)
	}

	// Wakes the hooks while a viewer holds "Local\ThreadInsight_<pid>_viewer", puts them to sleep when
	// it is gone (also a viewer that crashed: the event goes with its last handle). Awake from the
	// start (a viewer waited for the program): asleep once that viewer has come and gone, or has not
	// come in kWaitForViewerMs.
	DWORD WINAPI watch_viewer(void*)
	{
		SetThreadDescription(GetCurrentThread(), L"Thread::Insight (wakes the hooks)");
		InitOnceExecuteOnce(&g_init, create_block, nullptr, nullptr); // the viewer finds the program by its block
		g_block_made = true;
		wchar_t name[64];
		swprintf_s(name, L"Local\\ThreadInsight_%lu_viewer", GetCurrentProcessId());
		wchar_t rewake_name[64];
		swprintf_s(rewake_name, L"Local\\ThreadInsight_%lu_rewake", GetCurrentProcessId());
		bool seen = false;
		const ULONGLONG started = GetTickCount64();
		for (;;)
		{
			HANDLE viewer = OpenEventW(SYNCHRONIZE, FALSE, name);
			if (viewer)
				CloseHandle(viewer);
			if (viewer)
			{
				// A viewer that starts over (its Reset, in a program it has watched, or one stopped at a breakpoint) asks
				// for the shadow stacks to be made anew: the threads announce the frames they are in again. An auto-reset
				// event the viewer holds: one request, taken once.
				if (HANDLE rewake = OpenEventW(SYNCHRONIZE, FALSE, rewake_name))
				{
					if (WaitForSingleObject(rewake, 0) == WAIT_OBJECT_0)
						g_wake_gen.fetch_add(1, std::memory_order_release);
					CloseHandle(rewake);
				}
				seen = true;
				if (!lv_awake)
				{
					lv::os_wakes();
					g_wake_gen.fetch_add(1, std::memory_order_release); // before the hooks run: every thread rebuilds
					lv_awake = 1;
				}
			}
			else if (lv_awake && (seen || GetTickCount64() - started > lv::kWaitForViewerMs))
				lv_awake = 0;
			Sleep(200);
		}
	}
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID)
{
	if (reason == DLL_PROCESS_ATTACH)
	{
		// Never unloaded: the watcher thread, the IAT hooks and the DLL notification point into this DLL. A host
		// that loads and frees an instrumented plugin crashed when the runtime went with it (0xC0000005).
		HMODULE self;
		GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
			reinterpret_cast<LPCWSTR>(instance), &self);
		lv_vector_level = vector_level();
		if (HMODULE ntdll = GetModuleHandleW(L"ntdll.dll"))
			g_process_ends = reinterpret_cast<decltype(g_process_ends)>(GetProcAddress(ntdll, "RtlDllShutdownInProgress"));
		const DWORD slot = TlsAlloc();
		if (slot < kNoFastSlot)
			g_state_slot = slot;
		else if (slot != TLS_OUT_OF_INDEXES)
			TlsFree(slot);
		lv::os_install(instance); // the program's imports are resolved by now
		// A viewer waits for this program: awake from the first call (the start is recorded).
		if (HANDLE waiting = OpenEventW(SYNCHRONIZE, FALSE, lv::kWaitingViewerEvent))
		{
			CloseHandle(waiting);
			lv_awake = 1;
		}
		// Runs once the loader lock is free: makes the block and watches for a viewer.
		if (HANDLE watcher = CreateThread(nullptr, 64 * 1024, watch_viewer, nullptr, STACK_SIZE_PARAM_IS_A_RESERVATION, nullptr))
			CloseHandle(watcher);
	}
	else if (reason == DLL_THREAD_DETACH)
	{
		lv::os_thread_ends();
		release_state();
	}
	return TRUE;
}

// A hooked OS call starts. sp: the address of the hook's return address, which serves as the
// call's entry sp. Only inside hooked code: threads of the OS or of libraries that never call
// a hooked function get no slot for their OS calls.
void lv::os_enter(const void* api, uint64_t handle, void* sp, Thin thin)
{
	if (!tls_ready() || !lv_awake)
		return;
	ThreadState* s = t_state;
	if (!s && !(s = adopt()))
		return;
	check_awake(s, nullptr);
	if (!s->depth)
		return;
	const uint64_t entry_sp = reinterpret_cast<uint64_t>(sp);
	if (s->overflow)
	{
		if (entry_sp < s->overflow_sp)
			return; // made in a call deeper than kMaxDepth
		s->overflow = 0; // those calls were unwound by an exception
	}
	while (s->depth && s->stack[s->depth - 1].entry_sp <= entry_sp)
		--s->depth; // frames an exception left behind
	drop_left_behind(s);
	if (!s->depth)
		return;
	Lookup l = find_edge(s, s->stack[s->depth - 1].fn, api, sp, nullptr, true);
	while (!l.edge) // its caller was left behind by an exception
	{
		if (!s->depth)
			return;
		l = find_edge(s, s->stack[s->depth - 1].fn, api, sp, nullptr, true);
	}
	const bool room = frame_room(s);
	if (!room && short_of_stack(s))
		l.edge = &s->dropped;
	if (l.edge == &s->dropped)
		++s->slot->dropped; // once per call
	++l.edge->count;
	l.edge->last_object = handle;
	if (!room)
		return; // counted, as a function called at kMaxDepth: only its time is not known
	// Its caller makes OS calls: never muted by the runtime. Not for a signal that wakes no one: such a caller has nothing
	// to say but its count.
	if (thin != Thin::WakesNoOne)
		mark_os_caller(s->stack[s->depth - 1].fn);
	Frame& f = s->stack[s->depth++];
	f.entry_sp = entry_sp;
	f.fn = api;
	f.ret = *reinterpret_cast<const uint64_t*>(entry_sp);
	f.edge = l.edge;
	f.start = __rdtsc();
	f.object = handle;
	f.recorded = record_depth() != 0; // at any depth: OS calls are rare compared to calls, and the story needs them
	if (f.recorded && thin != Thin::Never && (os_muted(api) || signal_too_hot(s, api, f.start) && os_mute(api)))
	{
		uint64_t& last = s->thin_last[(handle * 0x9E3779B97F4A7C15ull) >> 61];
		f.recorded = thin == Thin::MayWake && f.start - last >= kThinTicks;
		if (f.recorded)
			last = f.start;
	}
	f.deep = false;
	if (f.recorded)
	{
		if (s->depth >= 2 && !s->stack[s->depth - 2].recorded)
			record_callers(s, s->depth - 2);
		record(s, f.start, api, handle, uint64_t(s->depth) << 1);
	}
}

unsigned lv::current_frames(const void** out, unsigned max, void* sp)
{
	if (!tls_ready() || !lv_awake)
		return 0;
	ThreadState* s = t_state;
	if (!s && !(s = adopt())) // as in os_enter: CreateThread asks before its os_enter
		return 0;
	check_awake(s, nullptr);
	const uint64_t entry_sp = reinterpret_cast<uint64_t>(sp);
	unsigned d = s->depth, n = 0;
	while (d && s->stack[d - 1].entry_sp <= entry_sp)
		--d; // frames an exception left behind
	while (d && n < max)
		out[n++] = s->stack[--d].fn;
	return n;
}

bool lv::os_recorded(const void* api, void* sp)
{
	if (!lv_awake || !tls_ready())
		return false;
	ThreadState* s = t_state;
	if (!s || !s->depth || s->wake_gen != g_wake_gen.load(std::memory_order_acquire) || !record_depth())
		return false;
	const Frame& own = s->stack[s->depth - 1];
	return own.entry_sp == reinterpret_cast<uint64_t>(sp) && own.fn == api && own.recorded;
}

void lv::os_waited_on(const void* api, void* sp, void* const* objects, unsigned count)
{
	if (!os_recorded(api, sp))
		return;
	ThreadState* s = t_state;
	const uint64_t now = __rdtsc();
	for (unsigned i = 0; i < count; ++i)
		record(s, now, api, reinterpret_cast<uint64_t>(objects[i]), (uint64_t(s->depth + 1) << 1) | 1 | uint64_t(lv::kWaitObject) << lv::kWaitResultShift);
}

// A mark, a call over at once (a thread pool callback starts: its submit's token), recorded also outside hooked code at the
// thread's root, as a hooked function's call would be: a pool's thread starts the callback in ntdll, where os_enter records
// nothing (and gives a thread without hooked frames no state, adopt). The callback is the program's own function: its
// thread gets its state here, as with its first hooked call.
void lv::os_mark(const void* api, uint64_t object, void* sp)
{
	if (!tls_ready() || !lv_awake)
		return;
	ThreadState* s = t_state;
	if (!s)
	{
		if (t_ended)
			return;
		s = create_state();
		if (!s)
			return; // no memory for its state: not recorded
	}
	check_awake(s, nullptr);
	const uint64_t entry_sp = reinterpret_cast<uint64_t>(sp);
	while (s->depth && s->stack[s->depth - 1].entry_sp <= entry_sp)
		--s->depth; // frames an exception left behind
	drop_left_behind(s);
	if (s->depth >= kMaxDepth || s->overflow)
		return;
	const void* caller;
	Lookup l;
	do
	{
		caller = s->depth ? s->stack[s->depth - 1].fn : nullptr;
		l = find_edge(s, caller, api, sp, nullptr, true);
	}
	while (!l.edge); // its caller was left behind by an exception (caught by the pool's or a library's code without hooks)
	if (l.edge == &s->dropped)
		++s->slot->dropped;
	++l.edge->count;
	l.edge->last_object = object;
	if (caller)
		mark_os_caller(caller);
	if (!record_depth())
		return;
	if (s->depth && !s->stack[s->depth - 1].recorded)
		record_callers(s, s->depth - 1);
	const uint64_t now = __rdtsc();
	record(s, now, api, object, uint64_t(s->depth + 1) << 1);
	record(s, now, api, object, (uint64_t(s->depth + 1) << 1) | 1);
}

void lv::os_exit(const void* api, void* sp, uint64_t how, uint64_t object)
{
	const uint64_t now = __rdtsc();
	if (!tls_ready())
		return;
	ThreadState* s = t_state;
	if (!lv_awake || !s || !s->depth || s->wake_gen != g_wake_gen.load(std::memory_order_acquire))
		return; // asleep, or entered before a wake-up (its frame is not on the rebuilt stack)
	const uint64_t entry_sp = reinterpret_cast<uint64_t>(sp);
	while (s->depth && s->stack[s->depth - 1].entry_sp < entry_sp)
		--s->depth;
	if (!s->depth || s->stack[s->depth - 1].entry_sp != entry_sp || s->stack[s->depth - 1].fn != api)
		return; // os_enter did not push it (outside hooked code)
	Frame& own = s->stack[--s->depth];
	own.edge->ticks += now - own.start;
	if (own.recorded && record_depth())
		record(s, now, own.fn, object == kNoObject ? 0 : object ? object : own.object, (uint64_t(s->depth + 1) << 1) | 1 | how);
}

// object: the function's rcx at entry, which is `this` for member functions (the reader decides
// which functions are members; for others it is the first argument).
// The thread's state at a hook: its TEB slot, else as before (tls_ready, t_state; a state made at the thread's first
// hooked call). Null: not recorded (the thread ends, no memory).
__declspec(noinline) ThreadState* slow_state(bool exiting)
{
	if (!tls_ready())
		return nullptr;
	ThreadState* s = t_state;
	if (s)
		return s;
	if (t_ended)
		return nullptr; // the thread ends: its exit hook finds no state either
	// A thread whose first call since the hooks woke up is a return: it is in functions entered while they slept (a
	// thread that ends: none).
	if (exiting && g_wake_gen.load(std::memory_order_acquire) == 0)
		return nullptr;
	return create_state(); // null: no memory for its state
}

extern "C" void lv_on_enter(const void* fn, void* hook_sp, const FrameRegs* regs, uint64_t object)
{
	ThreadState* s = fast_state();
	if (!s && !(s = slow_state(false)))
		return;
	check_awake(s, fn);

	// The caller is the top of the shadow stack, after dropping frames that an exception left
	// behind (no _pexit ran for them). Those are at the same level as this call or deeper.
	// The entry sp is only known after the pair lookup, so check with the hook sp first: any
	// stale frame is deeper than the caller's frame, and the caller's entry sp is above hook_sp.
	// The lookup makes no new pair for a stale frame (no edge then): the loop below drops it and looks up again.
	const uint64_t hsp = reinterpret_cast<uint64_t>(hook_sp);
	while (s->depth && s->stack[s->depth - 1].entry_sp <= hsp)
		--s->depth;
	drop_left_behind(s);
	const void* caller = s->depth ? s->stack[s->depth - 1].fn : nullptr;
	Lookup l;
	l.edge = find_edge_fast(s, caller, fn, l.entry_offset);
	if (!l.edge)
		l = find_edge(s, caller, fn, hook_sp, regs);
	const uint64_t entry_sp = hsp + l.entry_offset;
	while (!l.edge || s->depth && s->stack[s->depth - 1].entry_sp <= entry_sp)
	{
		// A stale frame between hook sp and entry sp, or frames left behind (off the stack already): look up the real caller.
		while (s->depth && s->stack[s->depth - 1].entry_sp <= entry_sp)
			--s->depth;
		caller = s->depth ? s->stack[s->depth - 1].fn : nullptr;
		l = find_edge(s, caller, fn, hook_sp, regs);
	}
	const bool room = frame_room(s);
	if (!room && short_of_stack(s))
		l.edge = &s->dropped;
	if (l.edge == &s->dropped)
		++s->slot->dropped; // once per call
	++l.edge->count;
	l.edge->last_object = object;

	// Calls deeper than kMaxDepth that an exception unwound (no exit hook ran): this call is not inside them.
	if (s->overflow && (room || entry_sp >= s->overflow_sp))
		s->overflow = 0;
	if (!room)
	{
		if (!s->overflow++)
			s->overflow_sp = entry_sp;
		return;
	}
	Frame& f = s->stack[s->depth++];
	f.entry_sp = entry_sp;
	f.fn = fn;
	f.ret = *reinterpret_cast<const uint64_t*>(entry_sp);
	f.edge = l.edge;
	f.start = __rdtsc();
	f.object = object;
	const uint32_t depth = record_depth();
	f.recorded = s->depth <= depth && !lv::os_muted(fn);
	if (f.recorded && too_hot(s, fn, f.start) && lv::os_mute(fn)) // not in the table (full): recorded, as the reader knows
		f.recorded = false;
	f.deep = depth != 0 && s->depth > depth;
	if (f.recorded)
	{
		// Below a caller not recorded for its depth (the reader raised its depth): it first. Only
		// then: a call in a muted caller is no reason (the reader knows its callers).
		if (s->depth >= 2 && s->stack[s->depth - 2].deep)
			record_callers(s, s->depth - 2);
		record(s, f.start, fn, object, uint64_t(s->depth) << 1);
	}
}

extern "C" void lv_on_exit(void* sp)
{
	const uint64_t now = __rdtsc();
	ThreadState* s = fast_state();
	if (!s && !(s = slow_state(true)))
		return;
	check_awake(s, nullptr, now);
	// At _pexit only the last pushes are left, so hook sp <= own entry sp. Frames that an
	// exception left behind were called from the body and lie below hook sp: drop them, then
	// pop the own frame.
	const uint64_t hsp = reinterpret_cast<uint64_t>(sp);
	if (s->overflow)
	{
		if (hsp <= s->overflow_sp)
		{
			--s->overflow; // one of the calls deeper than kMaxDepth
			return;
		}
		s->overflow = 0; // above all of them: an exception unwound them
	}
	while (s->depth && s->stack[s->depth - 1].entry_sp < hsp)
		--s->depth;
	if (!s->depth)
		return;
	Frame& own = s->stack[--s->depth];
	own.edge->ticks += now - own.start;
	if (own.recorded && record_depth())
		record(s, now, own.fn, own.object, (uint64_t(s->depth + 1) << 1) | 1);
}
