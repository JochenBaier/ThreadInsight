// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// OS call hooks of the ThreadInsight runtime (lv_os.cpp), and the runtime functions they call.
#pragma once

#include <cstdint>

#include <windows.h>

// The muted functions' table (OsHeader's), for the hooks' fast path in lv_hooks.asm; null without the OS block.
extern "C" const uint64_t* lv_mute_table;
// While a viewer wants the program (lv_runtime.cpp): else the OS hooks do as little as they can.
extern "C" volatile uint8_t lv_awake;

namespace lv
{
	// The program's last error stays what it was: what the runtime does can change it (no memory for an event).
	struct KeepsError
	{
		const DWORD error = GetLastError();
		~KeepsError() { SetLastError(error); }
	};

	// Patches the import tables of the program's modules (the EXE, DLLs in its folder, the C and
	// C++ runtime DLLs) so that calls of OS I/O and wait functions go through the hooks.
	void os_install(HINSTANCE runtime);

	// True if the reader muted the events of this function (see kMuteTableSize).
	bool os_muted(const void* fn);
	// Mutes fn from the runtime itself (the reader finds it in the table). False: not entered (the
	// runtime's share of the table is used up, or no place): fn stays recorded.
	bool os_mute(const void* fn);
	// How many of a slot's events (written: its events_written) the reader has not read yet, as it
	// published; 0 when it does not publish (OsHeader::reader_tick), and while it holds the program
	// at its start (hold_when_full: a full ring waits, nothing is lost).
	uint64_t os_unread(int slot, uint64_t written);

	// The calling thread ends (DLL_THREAD_DETACH): forgets the APCs queued to it that never ran.
	void os_thread_ends();

	// Before overwriting event `written - ring size` of a full ring: while the reader holds (see
	// kReadTableSize), waits until it has read it.
	void os_wait_for_reader(int slot, uint64_t written);
	// OsHeader::hold_when_full (null: no OS block), for a look before that call: after a ring's first lap every event
	// asked, while the reader holds only at a program's start.
	extern const volatile uint32_t* os_hold_flag;
	inline bool os_holding() { return os_hold_flag && *os_hold_flag; }

	// Before the hooks wake up for a viewer: what was not kept while they slept is forgotten.
	void os_wakes();

	// A signal muted by the reader (a loop of notify_one with nobody waiting made 18 million events a second, 60 million lost,
	// other threads' among them): counted as ever, but its events only where they can say who ended a wait.
	enum class Thin : uint8_t
	{
		Never,      // not a call that can be muted
		MayWake,    // muted: one event per object in about 0.1 ms (kThinTicks)
		WakesNoOne, // muted: none (a condition variable nobody waits on)
	};

	// Implemented in lv_runtime.cpp: count a hooked OS call as a call from the current function.
	void os_enter(const void* api, uint64_t handle, void* sp, Thin thin = Thin::Never);
	// how: kExitFailed (a signal that did not happen), WaitResult << kWaitResultShift. object: what ended the wait (0: the
	// call's object).
	// object: which of its several objects ended a wait; 0: the call's own, kNoObject: none that can be told.
	void os_exit(const void* api, void* sp, uint64_t how = 0, uint64_t object = 0);
	// A mark that is a call over at once, recorded also outside hooked code (at the thread's root): a pool callback starts.
	void os_mark(const void* api, uint64_t object, void* sp);
	constexpr uint64_t kNoObject = ~uint64_t(0);
	// Whether the call os_enter was just called for is recorded (its exit will be).
	bool os_recorded(const void* api, void* sp);
	// After os_enter and before os_exit, for a wait for all of several objects: the others (kWaitObject).
	void os_waited_on(const void* api, void* sp, void* const* objects, unsigned count);

	// Implemented in lv_runtime.cpp: the functions the current thread is in (innermost first, at
	// most max), below the hook whose return address is at sp.
	unsigned current_frames(const void** out, unsigned max, void* sp);
}
