// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// OS call hooks: the runtime replaces entries in the import tables (IAT) of the program's modules
// with the hooks below. A hook counts the call like a call of a hooked function (lv::os_enter /
// os_exit in lv_runtime.cpp, with the handle as the object) and then calls the real function.
// Patched are the EXE, the DLLs in its folder and the C/C++ runtime DLLs, because fwrite,
// std::ofstream and std::condition_variable call the OS from there. Entries are matched by the
// address they point to, not by name: Winsock is usually imported by ordinal.
// Handles get names (file path, peer address, console) in a table in "Local\ThreadInsight_<pid>_os".

#include <winsock2.h>
#include <ws2tcpip.h>

#include "lv_os.h"
#include "lv_shared.h"

#include <windows.h>
#include <intrin.h>
#include <psapi.h>

#include <atomic>
#include <cstdio>
#include <cwchar>

namespace
{
	enum Dll
	{
		kKernel, // kernel32.dll, or kernelbase.dll (where the API sets resolve to)
		kWinsock,
		kUser,
		kWinHttp,
		kSynthetic, // not an OS function: a part of one, at an address of the runtime's own (see aSignalObjectAndWaitSignal)
	};

	enum Api
	{
		aCreateFileW, aCreateFileA, aReadFile, aWriteFile, aFlushFileBuffers, aDeviceIoControl,
		aWaitForSingleObject, aWaitForSingleObjectEx, aWaitForMultipleObjects, aWaitForMultipleObjectsEx,
		aSleep, aSleepEx, aSleepConditionVariableSRW, aSleepConditionVariableCS, aWaitOnAddress,
		aGetQueuedCompletionStatus, aGetQueuedCompletionStatusEx,
		aAccept, aConnect, aRecv, aSend, aRecvFrom, aSendTo, aWSARecv, aWSASend, aSelect, aWSAPoll,
		aGetMessageW, aGetMessageA, aMsgWaitForMultipleObjects, aMsgWaitForMultipleObjectsEx,
		aSetEvent, aReleaseSemaphore, aWakeConditionVariable, aWakeAllConditionVariable, aWakeByAddressSingle,
		aWakeByAddressAll, aPostQueuedCompletionStatus, aPostMessageW, aPostMessageA, aPostThreadMessageW,
		aWinHttpSendRequest, aWinHttpWriteData, aWinHttpReceiveResponse, aWinHttpQueryDataAvailable, aWinHttpReadData,
		aCreateFile2, aEnterCriticalSection, aAcquireSRWLockExclusive, aAcquireSRWLockShared,
		// Not counted as calls, only for bookkeeping: closing forgets a handle's name, GetProcAddress
		// hands out the hooks (the static C runtime finds CreateFile2 that way), releasing an SRW
		// lock clears its owner, listen names a server's socket (its clients are then known by its
		// port, also when it takes them with AcceptEx, as asio does).
		aCloseHandle, aCloseSocket, aGetProcAddress, aReleaseSRWLockExclusive, aListen,
		// Counted, and noted in the thread start table.
		aCreateThread,
		// UDP with overlapped I/O (asio's async_send_to, async_receive_from).
		aWSASendTo, aWSARecvFrom,
		// accept with a condition function (cpp-httplib's server on Windows).
		aWSAAccept,
		// A mutex released: wakes a thread waiting on it (WaitForSingleObject on the mutex).
		aReleaseMutex,
		// Not counted: setting a waitable timer names its handle (a wait on it waits for time, not for a thread).
		aSetWaitableTimer, aSetWaitableTimerEx,
		// One call that signals one object and waits on another: counted as two, its signal (a call of a function that
		// is not in any DLL, "SignalObjectAndWait (signal)", on the signalled object) and then its wait (on the other).
		aSignalObjectAndWait, aSignalObjectAndWaitSignal,
		// An APC queued to a thread: wakes it in an alertable wait (SleepEx(.., TRUE), WaitFor*Ex), where the APC runs.
		// Its object is a token of this APC; when the APC starts to run, a call of "QueueUserAPC (runs)" (not in any DLL)
		// with the same token: the reader knows exactly which queuer woke which wait.
		aQueueUserAPC, aQueueUserAPCRuns,
		// Work given to the Windows thread pool: counted as a signal whose object is a token of this submit; when its
		// callback starts to run on a pool thread, a call of "thread pool callback (runs)" (not in any DLL) with the same
		// token, right before the callback (the reader links the submitter to it, and knows the thread is the pool's).
		aSubmitThreadpoolWork, aTrySubmitThreadpoolCallback, aQueueUserWorkItem, aPoolCallbackRuns,
		// Not counted: a work object's callback is wrapped when it is made; callbacks cancelled take back their submits; a
		// cleanup group's members closed free the places of its callbacks run once that never ran.
		aCreateThreadpoolWork, aWaitForThreadpoolWorkCallbacks, aCloseThreadpoolCleanupGroupMembers,
		// A pool callback's mutex released when it returns: counted as its release (the reader forgets the owner then; the
		// release itself comes later, which only makes it not know it a little earlier).
		aReleaseMutexWhenCallbackReturns,
		// Not counted: a mutex made or opened names its handle (the reader tells its owner from the waits that got it and
		// the ReleaseMutex calls; a wait on a handle not known as a mutex says nothing of an owner).
		aCreateMutexW, aCreateMutexA, aCreateMutexExW, aCreateMutexExA, aOpenMutexW, aOpenMutexA,
		kApiCount
	};

	struct ApiDef
	{
		const char* name;
		Dll dll;
		lv::OsKind kind;
		void* hook;
	};

	void* g_real[kApiCount]; // the OS function; also the callee address of its counted calls

	template <typename F>
	F real(Api api)
	{
		return reinterpret_cast<F>(g_real[api]);
	}

	// One hooked call: counted from the start of the hook to its end. GetLastError survives.
	struct Call
	{
		const void* api;
		void* sp;
		bool failed = false; // a signal that failed: its exit says so (a wait in another thread was not ended by it)
		lv::WaitResult ended = lv::kWaitNotKnown; // a wait: how it ended
		uint64_t by = 0;                          // ... and which of its several objects ended it
		Call(Api id, uint64_t object, void* return_address, lv::Thin thin = lv::Thin::Never) : api(g_real[id]), sp(return_address)
		{
			if (!lv_awake)
				return;
			const lv::KeepsError keeps; // a call that succeeds may leave the one from before it
			lv::os_enter(api, object, sp, thin);
		}
		~Call()
		{
			if (!lv_awake)
				return;
			const lv::KeepsError keeps;
			lv::os_exit(api, sp, (failed ? lv::kExitFailed : 0) | uint64_t(ended) << lv::kWaitResultShift, by);
		}
	};

#define LV_CALL(id, object) Call call_(id, uint64_t(object), _AddressOfReturnAddress())
// A signal the reader may mute when it floods the rings (lv::Thin).
#define LV_SIGNAL(id, object, thin) Call call_(id, uint64_t(object), _AddressOfReturnAddress(), thin)

	// The objects of a wait for several, where the call is recorded (none for more than Windows takes). For one of them:
	// copied before the wait, the program's array may be gone when it returns (an object deleted by the thread that
	// signalled it). For all of them: named now, the wait can last (the viewer keeps the signals on them); one that only asks
	// (ms 0) names them when it got them all, most get none (64 objects asked for in a loop filled the ring within 10 ms).
	struct WaitedOn
	{
		HANDLE handle[MAXIMUM_WAIT_OBJECTS];
		const DWORD count;
		const bool all, asks;
		bool known = false;
		WaitedOn(Call& call, DWORD n, const HANDLE* handles, bool for_all, DWORD ms) : count(n), all(for_all), asks(!ms)
		{
			if (n < 2 || n > MAXIMUM_WAIT_OBJECTS || !handles || !lv::os_recorded(call.api, call.sp))
				return;
			if (all && !asks)
				name(call, handles);
			else
				memcpy(handle, handles, n * sizeof(HANDLE));
			known = true;
		}
		void name(Call& call, const HANDLE* handles) const
		{
			const lv::KeepsError keeps;
			lv::os_waited_on(call.api, call.sp, handles + 1, count - 1);
		}
	};

	// How a wait for one object ended, from what it returned; or one for several (on). messages:
	// MsgWaitForMultipleObjects, which returns count for input (for all of them: for the objects and input).
	DWORD waited(Call& call, DWORD result, const WaitedOn* on = nullptr, bool messages = false)
	{
		const DWORD count = on ? on->count : 1, abandoned = result - WAIT_ABANDONED_0;
		const bool all = on && on->all;
		if (result == WAIT_TIMEOUT)
			call.ended = lv::kWaitTimeout;
		else if (result == WAIT_IO_COMPLETION)
			call.ended = lv::kWaitApc;
		else if (all && (result < count || abandoned < count || messages && result == count))
		{
			// With an abandoned mutex among them it got all of them too.
			call.ended = abandoned < count ? lv::kWaitAllAbandoned : lv::kWaitAll;
			if (on->known && on->asks)
				on->name(call, on->handle);
		}
		else if (result < count || abandoned < count)
		{
			call.ended = result < count ? lv::kWaitSignalled : lv::kWaitAbandoned;
			if (count > 1 && !all)
				call.by = on->known ? uint64_t(on->handle[result < count ? result : abandoned]) : lv::kNoObject;
		}
		else
			call.ended = messages && result == count ? lv::kWaitInput : lv::kWaitFailed;
		return result;
	}

	// ... for those that return FALSE and say why in the last error.
	BOOL waited(Call& call, BOOL ok)
	{
		call.ended = lv::kWaitSignalled;
		if (!ok)
		{
			const DWORD error = GetLastError();
			call.ended = error == ERROR_TIMEOUT || error == WAIT_TIMEOUT ? lv::kWaitTimeout
				: error == WAIT_IO_COMPLETION ? lv::kWaitApc : lv::kWaitFailed;
		}
		return ok;
	}

	// ---- Handle names ------------------------------------------------------------------------

	lv::OsHeader* g_os;
	lv::HandleInfo* g_handles;
	const uint64_t* g_mute; // written by the reader
	lv::LockOwner* g_locks;
	lv::ThreadStart* g_threads;
	uint64_t* g_read; // written by the reader: how far it read each slot's ring
	lv::HandleInfo* g_name_log;
	std::atomic<uint32_t> g_thread_next{ 0 };

	// Notes that the calling thread started this one (the reader connects them).
	// Whether this thread holds the loader lock: it runs a DLL's initialization (DllMain, global
	// objects' constructors) or its thread notifications. The PEB's LoaderLock (x64: at 0x110).
	bool in_loader()
	{
		const BYTE* peb = reinterpret_cast<const BYTE*>(__readgsqword(0x60));
		const auto lock = *reinterpret_cast<RTL_CRITICAL_SECTION* const*>(peb + 0x110);
		return lock && reinterpret_cast<DWORD_PTR>(lock->OwningThread) == GetCurrentThreadId();
	}

	void note_thread_start(DWORD thread, const void* const* frames, unsigned count)
	{
		if (!g_threads || !thread)
			return;
		lv::ThreadStart& e = g_threads[g_thread_next.fetch_add(1, std::memory_order_relaxed) & (lv::kThreadTableSize - 1)];
		std::atomic_ref<uint32_t> seq(e.seq);
		const uint32_t s = seq.load(std::memory_order_relaxed);
		seq.store(s | 1, std::memory_order_relaxed); // odd: being written
		std::atomic_thread_fence(std::memory_order_release);
		e.thread = thread;
		e.creator = GetCurrentThreadId();
		e.frames = count | (in_loader() ? lv::kStartedLoading : 0);
		for (unsigned i = 0; i < count && i < _countof(e.frame); ++i)
			e.frame[i] = reinterpret_cast<uint64_t>(frames[i]);
		seq.store((s | 1) + 1, std::memory_order_release); // even: done
	}

	// The first of a lock's places in the table (lv::LockOwner), the others follow it.
	unsigned lock_home(const void* lock)
	{
		return static_cast<unsigned>((reinterpret_cast<uint64_t>(lock) * 0x9E3779B97F4A7C15ull) >> 52) & (lv::kLockTableSize - 1);
	}
	// A place's owner and seq are one word, changed in one step.
	std::atomic_ref<uint64_t> owner_and_seq(lv::LockOwner& e)
	{
		static_assert(offsetof(lv::LockOwner, owner) == 8 && offsetof(lv::LockOwner, seq) == 12);
		return std::atomic_ref<uint64_t>(*reinterpret_cast<uint64_t*>(&e.owner));
	}
	uint64_t with_owner(DWORD owner, uint32_t seq) { return (uint64_t(seq) << 32) | owner; }

	// The lock's place, else the first free one. One that another lock is held in is left alone: it was overwritten, and
	// a deadlock on that lock was not found (its owner not known). Never waits: a place being written (seq odd) is passed over,
	// its writer may be a thread that does not run. All held (hardly ever: rather left over, their release not seen): the first one.
	void set_lock_owner(const void* lock, DWORD owner)
	{
		if (!g_locks)
			return;
		const unsigned home = lock_home(lock);
		for (unsigned i = 0; i <= lv::kLockPlaces; ++i)
		{
			const bool all_held = i == lv::kLockPlaces;
			lv::LockOwner& e = g_locks[(home + (all_held ? 0 : i)) & (lv::kLockTableSize - 1)];
			const auto both = owner_and_seq(e);
			const std::atomic_ref<uint64_t> address(e.lock);
			uint64_t now = both.load(std::memory_order_acquire);
			for (;;)
			{
				const uint32_t seq = static_cast<uint32_t>(now >> 32);
				if (seq & 1)
					break;
				// The exchanges succeed only if nobody wrote the place since: the lock's address read here is still its.
				if (address.load(std::memory_order_relaxed) == reinterpret_cast<uint64_t>(lock))
				{
					if (both.compare_exchange_weak(now, with_owner(owner, seq + 2), std::memory_order_acq_rel, std::memory_order_acquire))
						return;
				}
				else if (static_cast<DWORD>(now) && !all_held)
					break;
				else if (both.compare_exchange_weak(now, with_owner(0, seq + 1), std::memory_order_acq_rel, std::memory_order_acquire))
				{
					address.store(reinterpret_cast<uint64_t>(lock), std::memory_order_relaxed);
					both.store(with_owner(owner, seq + 2), std::memory_order_release);
					return;
				}
			}
		}
	}

	// Released by the thread that has it (called before: nobody else has the lock yet): no owner any more.
	void clear_lock_owner(const void* lock)
	{
		if (!g_locks)
			return;
		const unsigned home = lock_home(lock);
		for (unsigned i = 0; i < lv::kLockPlaces; ++i)
		{
			lv::LockOwner& e = g_locks[(home + i) & (lv::kLockTableSize - 1)];
			const auto both = owner_and_seq(e);
			uint64_t now = both.load(std::memory_order_acquire);
			while (static_cast<DWORD>(now) && std::atomic_ref<uint64_t>(e.lock).load(std::memory_order_relaxed) == reinterpret_cast<uint64_t>(lock))
				if (both.compare_exchange_weak(now, with_owner(0, static_cast<uint32_t>(now >> 32) + 2), std::memory_order_acq_rel, std::memory_order_acquire))
					return;
		}
	}
	SRWLOCK g_handle_lock = SRWLOCK_INIT;

	unsigned home(uint64_t handle)
	{
		return static_cast<unsigned>((handle * 0x9E3779B97F4A7C15ull) >> 54) & (lv::kHandleTableSize - 1);
	}

	// The handles named and not closed, by value (0: none): whether an I/O call's handle has its name is asked here, not in
	// the reader's table. That has 1,024 places, and once a program had used more handles each of its I/O calls named the
	// handle again (4,000 open files: WriteFile 35 us instead of 4, also without a viewer). Windows gives handle
	// values out one after another (4, 8, 12, ...), so each of the first 65,536 open ones has its own place; only pages used
	// take memory.
	constexpr unsigned kNamedSize = 1u << 16;
	std::atomic<uint64_t> g_named[kNamedSize];
	std::atomic<bool> g_named_shared{ false }; // two handles wanted one place: a handle not here may still be in the table

	std::atomic<uint64_t>& named_place(uint64_t handle)
	{
		// A value that is not a kernel handle's (WinHTTP's requests are addresses): hashed.
		return g_named[handle < kNamedSize * 4ull ? handle >> 2 : (handle * 0x9E3779B97F4A7C15ull) >> 48];
	}

	bool known(uint64_t handle)
	{
		return !g_handles /* nothing to record into */ || named_place(handle).load(std::memory_order_acquire) == handle;
	}

	// Its place in the reader's table, -1: none.
	int table_place(uint64_t handle)
	{
		unsigned i = home(handle);
		for (unsigned probe = 0; probe < 16; ++probe, i = (i + 1) & (lv::kHandleTableSize - 1))
		{
			const uint64_t h = std::atomic_ref<uint64_t>(g_handles[i].handle).load(std::memory_order_acquire);
			if (h == handle)
				return static_cast<int>(i);
			if (!h)
				break;
		}
		return -1;
	}

	// Appends a naming or a close to the naming log (under g_handle_lock: one writer at a time).
	void log_name(const lv::HandleInfo& from, uint32_t kind, uint64_t since)
	{
		if (!g_name_log)
			return;
		const uint32_t n = g_os->name_log_written;
		lv::HandleInfo& r = g_name_log[n & (lv::kNameLogSize - 1)];
		std::atomic_ref<uint32_t> seq(r.seq);
		seq.store(r.seq + 1, std::memory_order_relaxed); // odd: being written
		std::atomic_thread_fence(std::memory_order_release);
		r.handle = from.handle;
		r.kind = kind;
		r.accepted = from.accepted;
		r.local_port = from.local_port;
		r.since = since;
		wmemcpy(r.name, from.name, wcslen(from.name) + 1);
		seq.store(r.seq + 1, std::memory_order_release); // even: done
		std::atomic_ref<uint32_t>(g_os->name_log_written).store(n + 1, std::memory_order_release);
	}

	// A handle was closed: its value can come back for another file or socket, maybe opened
	// in a way the hooks do not see. The old name stays (for the calls before) until then.
	void forget_handle(uint64_t handle)
	{
		if (!g_handles || !handle || !known(handle) && !g_named_shared.load(std::memory_order_relaxed))
			return; // (most handles closed have no name: events, threads)
		AcquireSRWLockExclusive(&g_handle_lock);
		const int at = table_place(handle);
		const bool was_named = known(handle);
		if (was_named)
			named_place(handle).store(0, std::memory_order_release);
		if (at >= 0 && !(g_handles[at].kind & lv::kHandleClosed))
		{
			lv::HandleInfo& e = g_handles[at];
			std::atomic_ref<uint32_t> seq(e.seq);
			seq.store(e.seq + 1, std::memory_order_relaxed);
			std::atomic_thread_fence(std::memory_order_release);
			e.kind |= lv::kHandleClosed;
			seq.store(e.seq + 1, std::memory_order_release);
			log_name(e, e.kind, __rdtsc());
		}
		else if (at < 0 && was_named)
		{
			// Another handle's name took its place in the table: the reader has its name from the log, and the close too.
			lv::HandleInfo closed = {};
			closed.handle = handle;
			log_name(closed, lv::kHandleUnknown | lv::kHandleClosed, __rdtsc());
		}
		ReleaseSRWLockExclusive(&g_handle_lock);
	}

	// Writes (or overwrites: handle values are reused after a close) the name of a handle.
	void set_handle(uint64_t handle, lv::HandleKind kind, const wchar_t* name, bool accepted = false, unsigned local_port = 0)
	{
		if (!g_handles || !handle)
			return;
		AcquireSRWLockExclusive(&g_handle_lock);
		// Its own place or a free one; table full around home: a closed handle's, else the entry at home is replaced.
		unsigned i = home(handle), at = i;
		bool closed = false;
		for (unsigned probe = 0; probe < 16; ++probe, i = (i + 1) & (lv::kHandleTableSize - 1))
			if (g_handles[i].handle == handle || !g_handles[i].handle)
			{
				at = i;
				break;
			}
			else if (!closed && (g_handles[i].kind & lv::kHandleClosed))
			{
				at = i;
				closed = true;
			}
		lv::HandleInfo& e = g_handles[at];
		std::atomic_ref<uint32_t> seq(e.seq);
		seq.store(e.seq + 1, std::memory_order_relaxed); // odd: being written
		std::atomic_thread_fence(std::memory_order_release);
		e.kind = kind;
		e.accepted = accepted;
		e.local_port = local_port;
		e.since = __rdtsc();
		// A long path keeps its end (folder, file, extension: what names it), not its start.
		const size_t length = wcslen(name), room = _countof(e.name) - 1;
		if (length > room)
		{
			e.name[0] = 0x2026; // horizontal ellipsis
			wcsncpy_s(e.name + 1, room, name + (length - (room - 1)), _TRUNCATE);
		}
		else
			wcsncpy_s(e.name, name, _TRUNCATE);
		std::atomic_ref<uint64_t>(e.handle).store(handle, std::memory_order_relaxed);
		seq.store(e.seq + 1, std::memory_order_release); // even: done
		log_name(e, e.kind, e.since);
		if (const uint64_t before = named_place(handle).exchange(handle, std::memory_order_acq_rel); before && before != handle)
			g_named_shared.store(true, std::memory_order_relaxed);
		ReleaseSRWLockExclusive(&g_handle_lock);
	}

	template <typename F>
	F winsock(const char* name)
	{
		HMODULE ws = GetModuleHandleW(L"ws2_32.dll");
		return ws ? reinterpret_cast<F>(GetProcAddress(ws, name)) : nullptr;
	}

	// What a socket's name has room for: "udp " or "unix " and a path of 108 characters (a longer text is cut off, never
	// more than fits: swprintf_s ends the program then, as it did for a path of 75 characters).
	constexpr size_t kAddressText = 128;

	// The program's address, not yet checked by Windows (connect and sendto are named before the call): it can be shorter
	// than its family's, or not be there at all; Windows returns an error for it, the program crashed here.
	bool copy_address(const sockaddr* from, int length, sockaddr_storage* to)
	{
		if (!from || length < int(sizeof(from->sa_family)))
			return false;
		SIZE_T read = 0;
		const SIZE_T size = min(SIZE_T(length), sizeof(*to));
		return ReadProcessMemory(GetCurrentProcess(), from, to, size, &read) && read == size;
	}

	// "127.0.0.1:4840", "[::1]:4840"; "" for an address shorter than its family's. length: of the address in a.
	void format_address(const sockaddr_storage& address, int length, wchar_t (&out)[kAddressText], unsigned* port = nullptr)
	{
		out[0] = 0;
		const auto a = reinterpret_cast<const sockaddr*>(&address);
		if (a->sa_family == AF_INET && length >= int(sizeof(sockaddr_in)))
		{
			auto in = reinterpret_cast<const sockaddr_in*>(a);
			const auto* b = reinterpret_cast<const unsigned char*>(&in->sin_addr);
			_snwprintf_s(out, _TRUNCATE, L"%u.%u.%u.%u:%u", b[0], b[1], b[2], b[3], _byteswap_ushort(in->sin_port));
			if (port)
				*port = _byteswap_ushort(in->sin_port);
		}
		else if (a->sa_family == AF_INET6 && length >= int(sizeof(sockaddr_in6)))
		{
			auto in = reinterpret_cast<const sockaddr_in6*>(a);
			const auto* b = in->sin6_addr.u.Byte;
			static const unsigned char mapped[12] = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF };
			if (memcmp(b, mapped, 12) == 0)
				_snwprintf_s(out, _TRUNCATE, L"%u.%u.%u.%u:%u", b[12], b[13], b[14], b[15], _byteswap_ushort(in->sin6_port));
			else
			{
				wchar_t text[64] = L"?";
				if (auto ntop = winsock<decltype(&InetNtopW)>("InetNtopW"))
					ntop(AF_INET6, &in->sin6_addr, text, 64);
				_snwprintf_s(out, _TRUNCATE, L"[%s]:%u", text, _byteswap_ushort(in->sin6_port));
			}
			if (port)
				*port = _byteswap_ushort(in->sin6_port);
		}
		else if (a->sa_family == 1 /* AF_UNIX */)
		{
			// "unix C:\Temp\zmq-1a2b": the path names the socket pair a program makes to wake its own thread (ZeroMQ's
			// signaler): the connecting side and the accepted side are named alike.
			const char* path = reinterpret_cast<const char*>(a) + 2;
			char narrow[108 + 1] = {};
			memcpy(narrow, path, min(max(length - 2, 0), 108)); // only as much as the program gave
			wchar_t wide[108 + 1] = {};
			MultiByteToWideChar(CP_ACP, 0, narrow, -1, wide, 108 + 1);
			_snwprintf_s(out, _TRUNCATE, L"unix %s", wide[0] ? wide : L"(unnamed)");
		}
	}

	// A listening socket's own address: what an accepted unix socket is named after.
	bool listener_address(SOCKET listener, sockaddr_storage* address, int* length)
	{
		*length = sizeof(*address);
		auto name = winsock<decltype(&getsockname)>("getsockname");
		return name && name(listener, reinterpret_cast<sockaddr*>(address), length) == 0 && address->ss_family == 1 /* AF_UNIX */;
	}

	unsigned local_port(SOCKET s)
	{
		sockaddr_storage local = {};
		int length = sizeof(local);
		auto name = winsock<decltype(&getsockname)>("getsockname");
		unsigned port = 0;
		wchar_t text[kAddressText];
		if (name && name(s, reinterpret_cast<sockaddr*>(&local), &length) == 0)
			format_address(local, length, text, &port);
		return port;
	}

	// A socket: named by its peer, or "listening :port" without one.
	// given, given_length: the peer's address as the program has it (connect, sendto); one that can't be read is as none.
	void describe_socket(SOCKET s, bool accepted, const sockaddr* given = nullptr, int given_length = 0)
	{
		wchar_t text[kAddressText + 4]; // "udp " before it
		sockaddr_storage address = {};
		int length = sizeof(address);
		bool peer = copy_address(given, given_length, &address);
		if (peer)
			length = min(given_length, int(sizeof(address)));
		else if (auto get_peer = winsock<decltype(&getpeername)>("getpeername"); get_peer && !given)
			peer = get_peer(s, reinterpret_cast<sockaddr*>(&address), &length) == 0;
		const unsigned port = local_port(s);
		// UDP: no clients, no peer (unless connected or sent to): "udp 239.1.1.1:5000", "udp :5000".
		int type = 0, type_length = sizeof(type);
		auto option = winsock<decltype(&getsockopt)>("getsockopt");
		const bool datagram = option && option(s, SOL_SOCKET, SO_TYPE, reinterpret_cast<char*>(&type), &type_length) == 0 && type == SOCK_DGRAM;
		wchar_t address_text[kAddressText] = L"";
		if (peer)
			format_address(address, length, address_text);
		if (datagram)
			peer ? _snwprintf_s(text, _TRUNCATE, L"udp %s", address_text) : _snwprintf_s(text, _TRUNCATE, L"udp :%u", port);
		else if (peer)
			wcscpy_s(text, address_text);
		else
			_snwprintf_s(text, _TRUNCATE, L"listening :%u", port);
		set_handle(uint64_t(s), lv::kHandleSocket, text, accepted && !datagram, datagram ? 0 : port);
	}

	bool is_socket(HANDLE h)
	{
		int type = 0, length = sizeof(type);
		auto option = winsock<decltype(&getsockopt)>("getsockopt");
		return option && option(SOCKET(h), SOL_SOCKET, SO_TYPE, reinterpret_cast<char*>(&type), &length) == 0;
	}

	// A handle seen for the first time in ReadFile/WriteFile/...: what is it?
	void describe_handle(HANDLE h)
	{
		wchar_t text[1024]; // a longer path than HandleInfo::name keeps its end
		switch (GetFileType(h))
		{
		case FILE_TYPE_DISK:
		{
			DWORD n = GetFinalPathNameByHandleW(h, text, _countof(text), FILE_NAME_NORMALIZED);
			const wchar_t* path = n && n < _countof(text) ? text : L"file";
			if (wcsncmp(path, L"\\\\?\\UNC\\", 8) == 0)
			{
				text[6] = L'\\'; // "\\?\UNC\server\share": as a person writes it, "\\server\share"
				path += 6;
			}
			else if (wcsncmp(path, L"\\\\?\\", 4) == 0)
				path += 4;
			set_handle(uint64_t(h), lv::kHandleFile, path);
			break;
		}
		case FILE_TYPE_CHAR:
		{
			DWORD mode;
			if (GetConsoleMode(h, &mode))
				set_handle(uint64_t(h), lv::kHandleConsole, L"console");
			else
				set_handle(uint64_t(h), lv::kHandleDevice, L"device");
			break;
		}
		case FILE_TYPE_PIPE:
		{
			if (is_socket(h))
			{
				describe_socket(SOCKET(h), false);
				break;
			}
			struct
			{
				FILE_NAME_INFO info;
				wchar_t more[MAX_PATH];
			} name = {};
			if (GetFileInformationByHandleEx(h, FileNameInfo, &name, sizeof(name)))
			{
				name.info.FileName[min(name.info.FileNameLength / 2, DWORD(MAX_PATH))] = 0;
				swprintf_s(text, L"pipe %s", name.info.FileName);
			}
			else
				wcscpy_s(text, L"pipe");
			set_handle(uint64_t(h), lv::kHandlePipe, text);
			break;
		}
		default:
			set_handle(uint64_t(h), lv::kHandleUnknown, L"handle");
		}
	}

	// Asleep: not named (nobody sees it), but at its first call once a viewer is there.
	void note_handle(HANDLE h)
	{
		if (lv_awake && h && h != INVALID_HANDLE_VALUE && !known(uint64_t(h)))
		{
			const lv::KeepsError keeps; // the program's call after it may leave the error from before
			describe_handle(h);
		}
	}

	void note_socket(SOCKET s)
	{
		if (lv_awake && s != INVALID_SOCKET && !known(uint64_t(s)))
		{
			const lv::KeepsError keeps;
			describe_socket(s, false);
		}
	}

	// A file just opened: the value may have been used for another file before. Asleep only that is taken back, naming it
	// costs more than opening it (CreateFile and CloseHandle 62 us instead of 24): its first call names it.
	void new_handle(HANDLE h)
	{
		const lv::KeepsError keeps;
		if (lv_awake)
			describe_handle(h);
		else
			forget_handle(uint64_t(h));
	}

	// A socket about to be connected while asleep: named for another address before, perhaps.
	void new_socket(SOCKET s)
	{
		const lv::KeepsError keeps;
		if (s != INVALID_SOCKET)
			forget_handle(uint64_t(s));
	}

	// A WinHTTP request: named by its URL (WinHTTP does its socket I/O inside winhttp.dll, which is
	// not patched, so its own calls are hooked instead).
	void note_request(void* request)
	{
		if (!lv_awake || !request || known(uint64_t(request)))
			return;
		using QueryOption = BOOL(WINAPI*)(void*, DWORD, void*, DWORD*);
		HMODULE winhttp = GetModuleHandleW(L"winhttp.dll");
		auto query = winhttp ? reinterpret_cast<QueryOption>(GetProcAddress(winhttp, "WinHttpQueryOption")) : nullptr;
		wchar_t url[512] = L"web request";
		DWORD size = sizeof(url);
		const DWORD error = GetLastError();
		if (query && !query(request, 34 /* WINHTTP_OPTION_URL */, url, &size))
			wcscpy_s(url, L"web request");
		SetLastError(error);
		set_handle(uint64_t(request), lv::kHandleSocket, url);
	}

	// ---- Hooks ------------------------------------------------------------------------------

	HANDLE WINAPI hook_CreateFileW(LPCWSTR name, DWORD access, DWORD share, LPSECURITY_ATTRIBUTES sa, DWORD disposition, DWORD flags, HANDLE templ)
	{
		HANDLE h;
		{
			LV_CALL(aCreateFileW, 0);
			h = real<decltype(&CreateFileW)>(aCreateFileW)(name, access, share, sa, disposition, flags, templ);
		}
		if (h != INVALID_HANDLE_VALUE)
			new_handle(h);
		return h;
	}

	HANDLE WINAPI hook_CreateFile2(LPCWSTR name, DWORD access, DWORD share, DWORD disposition, LPCREATEFILE2_EXTENDED_PARAMETERS parameters)
	{
		HANDLE h;
		{
			LV_CALL(aCreateFile2, 0);
			h = real<decltype(&CreateFile2)>(aCreateFile2)(name, access, share, disposition, parameters);
		}
		if (h != INVALID_HANDLE_VALUE)
			new_handle(h);
		return h;
	}

	BOOL WINAPI hook_CloseHandle(HANDLE h)
	{
		forget_handle(uint64_t(h));
		return real<decltype(&CloseHandle)>(aCloseHandle)(h);
	}

	int WSAAPI hook_closesocket(SOCKET s)
	{
		forget_handle(uint64_t(s));
		return real<decltype(&closesocket)>(aCloseSocket)(s);
	}

	HANDLE WINAPI hook_CreateThread(LPSECURITY_ATTRIBUTES sa, SIZE_T stack, LPTHREAD_START_ROUTINE start, LPVOID parameter, DWORD flags, LPDWORD id)
	{
		HANDLE h;
		DWORD thread = 0;
		const void* frames[16];
		const unsigned count = lv::current_frames(frames, 16, _AddressOfReturnAddress()); // where it is started
		{
			LV_CALL(aCreateThread, 0);
			h = real<decltype(&CreateThread)>(aCreateThread)(sa, stack, start, parameter, flags, &thread);
		}
		if (h)
		{
			const DWORD error = GetLastError();
			note_thread_start(thread, frames, count);
			SetLastError(error);
		}
		if (id)
			*id = thread;
		return h;
	}

	int WSAAPI hook_listen(SOCKET s, int backlog)
	{
		const int result = real<decltype(&listen)>(aListen)(s, backlog);
		if (result == 0)
		{
			const DWORD error = GetLastError();
			describe_socket(s, false); // "listening :47124"
			SetLastError(error);
		}
		return result;
	}

	// For GetProcAddress: the hook of a hooked OS function (g_targets), else the address itself.
	FARPROC hook_for(FARPROC address);

	FARPROC WINAPI hook_GetProcAddress(HMODULE module, LPCSTR name)
	{
		// A program (or its C runtime) that looks up a hooked OS function gets the hook.
		return hook_for(real<decltype(&GetProcAddress)>(aGetProcAddress)(module, name));
	}

	HANDLE WINAPI hook_CreateFileA(LPCSTR name, DWORD access, DWORD share, LPSECURITY_ATTRIBUTES sa, DWORD disposition, DWORD flags, HANDLE templ)
	{
		HANDLE h;
		{
			LV_CALL(aCreateFileA, 0);
			h = real<decltype(&CreateFileA)>(aCreateFileA)(name, access, share, sa, disposition, flags, templ);
		}
		if (h != INVALID_HANDLE_VALUE)
			new_handle(h);
		return h;
	}

	BOOL WINAPI hook_ReadFile(HANDLE h, LPVOID buffer, DWORD size, LPDWORD read, LPOVERLAPPED overlapped)
	{
		note_handle(h);
		LV_CALL(aReadFile, h);
		return real<decltype(&ReadFile)>(aReadFile)(h, buffer, size, read, overlapped);
	}

	BOOL WINAPI hook_WriteFile(HANDLE h, LPCVOID buffer, DWORD size, LPDWORD written, LPOVERLAPPED overlapped)
	{
		note_handle(h);
		LV_CALL(aWriteFile, h);
		return real<decltype(&WriteFile)>(aWriteFile)(h, buffer, size, written, overlapped);
	}

	BOOL WINAPI hook_FlushFileBuffers(HANDLE h)
	{
		note_handle(h);
		LV_CALL(aFlushFileBuffers, h);
		return real<decltype(&FlushFileBuffers)>(aFlushFileBuffers)(h);
	}

	BOOL WINAPI hook_DeviceIoControl(HANDLE h, DWORD code, LPVOID in, DWORD in_size, LPVOID out, DWORD out_size, LPDWORD returned, LPOVERLAPPED overlapped)
	{
		note_handle(h);
		LV_CALL(aDeviceIoControl, h);
		return real<decltype(&DeviceIoControl)>(aDeviceIoControl)(h, code, in, in_size, out, out_size, returned, overlapped);
	}

	DWORD WINAPI hook_WaitForSingleObject(HANDLE h, DWORD ms)
	{
		LV_CALL(aWaitForSingleObject, h);
		return waited(call_, real<decltype(&WaitForSingleObject)>(aWaitForSingleObject)(h, ms));
	}

	DWORD WINAPI hook_WaitForSingleObjectEx(HANDLE h, DWORD ms, BOOL alertable)
	{
		LV_CALL(aWaitForSingleObjectEx, h);
		return waited(call_, real<decltype(&WaitForSingleObjectEx)>(aWaitForSingleObjectEx)(h, ms, alertable));
	}

	DWORD WINAPI hook_WaitForMultipleObjects(DWORD count, const HANDLE* handles, BOOL all, DWORD ms)
	{
		LV_CALL(aWaitForMultipleObjects, count && handles ? handles[0] : nullptr);
		const WaitedOn on(call_, count, handles, all, ms);
		return waited(call_, real<decltype(&WaitForMultipleObjects)>(aWaitForMultipleObjects)(count, handles, all, ms), &on);
	}

	DWORD WINAPI hook_WaitForMultipleObjectsEx(DWORD count, const HANDLE* handles, BOOL all, DWORD ms, BOOL alertable)
	{
		LV_CALL(aWaitForMultipleObjectsEx, count && handles ? handles[0] : nullptr);
		const WaitedOn on(call_, count, handles, all, ms);
		return waited(call_, real<decltype(&WaitForMultipleObjectsEx)>(aWaitForMultipleObjectsEx)(count, handles, all, ms, alertable), &on);
	}

	void WINAPI hook_Sleep(DWORD ms)
	{
		LV_CALL(aSleep, 0);
		real<decltype(&Sleep)>(aSleep)(ms);
	}

	DWORD WINAPI hook_SleepEx(DWORD ms, BOOL alertable)
	{
		LV_CALL(aSleepEx, 0);
		const DWORD result = real<decltype(&SleepEx)>(aSleepEx)(ms, alertable);
		if (result == WAIT_IO_COMPLETION)
			call_.ended = lv::kWaitApc;
		return result;
	}

	BOOL WINAPI hook_SleepConditionVariableSRW(PCONDITION_VARIABLE cv, PSRWLOCK lock, DWORD ms, ULONG flags)
	{
		// The lock is released while it sleeps, and taken again before it returns.
		const bool exclusive = !(flags & CONDITION_VARIABLE_LOCKMODE_SHARED);
		if (exclusive && lv_awake)
			clear_lock_owner(lock);
		BOOL result;
		{
			LV_CALL(aSleepConditionVariableSRW, cv);
			result = waited(call_, real<decltype(&SleepConditionVariableSRW)>(aSleepConditionVariableSRW)(cv, lock, ms, flags));
		}
		if (exclusive && lv_awake)
			set_lock_owner(lock, GetCurrentThreadId());
		return result;
	}

	// Locks: only a lock that is taken is a wait worth recording (and a call worth counting); an
	// uncontended lock costs a try more. An SRW lock's owner goes into the lock table for the reader (a critical section
	// has it itself: read there).
	// Asleep: Windows' own call, nothing more (two atomic writes per lock and unlock made a std::mutex 32 ns instead of 14). A lock taken while asleep has no owner shown until it is taken again.
	void WINAPI hook_EnterCriticalSection(LPCRITICAL_SECTION cs)
	{
		if (!lv_awake)
			return real<decltype(&EnterCriticalSection)>(aEnterCriticalSection)(cs);
		if (TryEnterCriticalSection(cs))
			return;
		LV_CALL(aEnterCriticalSection, cs);
		real<decltype(&EnterCriticalSection)>(aEnterCriticalSection)(cs);
	}

	void WINAPI hook_AcquireSRWLockExclusive(PSRWLOCK lock)
	{
		if (!lv_awake)
			return real<decltype(&AcquireSRWLockExclusive)>(aAcquireSRWLockExclusive)(lock);
		if (!TryAcquireSRWLockExclusive(lock))
		{
			LV_CALL(aAcquireSRWLockExclusive, lock);
			real<decltype(&AcquireSRWLockExclusive)>(aAcquireSRWLockExclusive)(lock);
		}
		set_lock_owner(lock, GetCurrentThreadId());
	}

	void WINAPI hook_ReleaseSRWLockExclusive(PSRWLOCK lock)
	{
		if (lv_awake)
			clear_lock_owner(lock);
		real<decltype(&ReleaseSRWLockExclusive)>(aReleaseSRWLockExclusive)(lock);
	}

	void WINAPI hook_AcquireSRWLockShared(PSRWLOCK lock)
	{
		if (!lv_awake)
			return real<decltype(&AcquireSRWLockShared)>(aAcquireSRWLockShared)(lock);
		if (TryAcquireSRWLockShared(lock))
			return;
		LV_CALL(aAcquireSRWLockShared, lock);
		real<decltype(&AcquireSRWLockShared)>(aAcquireSRWLockShared)(lock);
	}

	BOOL WINAPI hook_SleepConditionVariableCS(PCONDITION_VARIABLE cv, PCRITICAL_SECTION cs, DWORD ms)
	{
		LV_CALL(aSleepConditionVariableCS, cv);
		return waited(call_, real<decltype(&SleepConditionVariableCS)>(aSleepConditionVariableCS)(cv, cs, ms));
	}

	using WaitOnAddressFn = BOOL(WINAPI*)(volatile VOID*, PVOID, SIZE_T, DWORD);
	BOOL WINAPI hook_WaitOnAddress(volatile VOID* address, PVOID compare, SIZE_T size, DWORD ms)
	{
		LV_CALL(aWaitOnAddress, address);
		return waited(call_, real<WaitOnAddressFn>(aWaitOnAddress)(address, compare, size, ms));
	}

	BOOL WINAPI hook_GetQueuedCompletionStatus(HANDLE port, LPDWORD bytes, PULONG_PTR key, LPOVERLAPPED* overlapped, DWORD ms)
	{
		LV_CALL(aGetQueuedCompletionStatus, port);
		const BOOL ok = waited(call_, real<decltype(&GetQueuedCompletionStatus)>(aGetQueuedCompletionStatus)(port, bytes, key, overlapped, ms));
		if (!ok && overlapped && *overlapped)
			call_.ended = lv::kWaitSignalled; // the completion of an I/O that failed (its error, also a timeout's, is the last error)
		return ok;
	}

	BOOL WINAPI hook_GetQueuedCompletionStatusEx(HANDLE port, LPOVERLAPPED_ENTRY entries, ULONG count, PULONG removed, DWORD ms, BOOL alertable)
	{
		LV_CALL(aGetQueuedCompletionStatusEx, port);
		return waited(call_, real<decltype(&GetQueuedCompletionStatusEx)>(aGetQueuedCompletionStatusEx)(port, entries, count, removed, ms, alertable));
	}

	SOCKET WSAAPI hook_accept(SOCKET s, sockaddr* address, int* length)
	{
		SOCKET client;
		{
			note_socket(s);
			LV_CALL(aAccept, s);
			client = real<decltype(&accept)>(aAccept)(s, address, length);
		}
		if (client != INVALID_SOCKET)
		{
			const DWORD error = GetLastError();
			sockaddr_storage unix_listener = {};
			int length_of_it = 0;
			if (listener_address(s, &unix_listener, &length_of_it))
				describe_socket(client, true, reinterpret_cast<sockaddr*>(&unix_listener), length_of_it); // "unix <path>": as its peer's end
			else
				describe_socket(client, true);
			SetLastError(error);
		}
		return client;
	}

	SOCKET WSAAPI hook_WSAAccept(SOCKET s, sockaddr* address, LPINT length, LPCONDITIONPROC condition, DWORD_PTR data)
	{
		SOCKET client;
		{
			note_socket(s);
			LV_CALL(aWSAAccept, s);
			client = real<decltype(&WSAAccept)>(aWSAAccept)(s, address, length, condition, data);
		}
		if (client != INVALID_SOCKET)
		{
			const DWORD error = GetLastError();
			sockaddr_storage unix_listener = {};
			int length_of_it = 0;
			if (listener_address(s, &unix_listener, &length_of_it))
				describe_socket(client, true, reinterpret_cast<sockaddr*>(&unix_listener), length_of_it); // "unix <path>": as its peer's end
			else
				describe_socket(client, true);
			SetLastError(error);
		}
		return client;
	}

	int WSAAPI hook_connect(SOCKET s, const sockaddr* address, int length)
	{
		// Named by the address it connects to before the call: the call's event is the socket's
		// (named after it, a reused socket value would carry the last socket's name for it).
		// Asleep as in new_handle: an earlier name taken back, its first call once a viewer is there names it.
		if (!lv_awake)
			new_socket(s);
		else if (address)
		{
			const lv::KeepsError keeps;
			describe_socket(s, false, address, length); // also while a non-blocking connect is pending
		}
		LV_CALL(aConnect, s);
		return real<decltype(&connect)>(aConnect)(s, address, length);
	}

	int WSAAPI hook_recv(SOCKET s, char* buffer, int size, int flags)
	{
		note_socket(s);
		LV_CALL(aRecv, s);
		return real<decltype(&recv)>(aRecv)(s, buffer, size, flags);
	}

	int WSAAPI hook_send(SOCKET s, const char* buffer, int size, int flags)
	{
		note_socket(s);
		LV_CALL(aSend, s);
		return real<decltype(&send)>(aSend)(s, buffer, size, flags);
	}

	int WSAAPI hook_recvfrom(SOCKET s, char* buffer, int size, int flags, sockaddr* from, int* length)
	{
		note_socket(s);
		LV_CALL(aRecvFrom, s);
		return real<decltype(&recvfrom)>(aRecvFrom)(s, buffer, size, flags, from, length);
	}

	int WSAAPI hook_sendto(SOCKET s, const char* buffer, int size, int flags, const sockaddr* to, int length)
	{
		if (lv_awake && s != INVALID_SOCKET && !known(uint64_t(s)))
		{
			const lv::KeepsError keeps;
			describe_socket(s, false, to, length); // "udp 239.1.1.1:5000": where it sends to
		}
		LV_CALL(aSendTo, s);
		return real<decltype(&sendto)>(aSendTo)(s, buffer, size, flags, to, length);
	}

	int WSAAPI hook_WSARecv(SOCKET s, LPWSABUF buffers, DWORD count, LPDWORD received, LPDWORD flags, LPWSAOVERLAPPED overlapped, LPWSAOVERLAPPED_COMPLETION_ROUTINE routine)
	{
		note_socket(s);
		LV_CALL(aWSARecv, s);
		return real<decltype(&WSARecv)>(aWSARecv)(s, buffers, count, received, flags, overlapped, routine);
	}

	int WSAAPI hook_WSASend(SOCKET s, LPWSABUF buffers, DWORD count, LPDWORD sent, DWORD flags, LPWSAOVERLAPPED overlapped, LPWSAOVERLAPPED_COMPLETION_ROUTINE routine)
	{
		note_socket(s);
		LV_CALL(aWSASend, s);
		return real<decltype(&WSASend)>(aWSASend)(s, buffers, count, sent, flags, overlapped, routine);
	}

	int WSAAPI hook_WSASendTo(SOCKET s, LPWSABUF buffers, DWORD count, LPDWORD sent, DWORD flags, const sockaddr* to, int length,
		LPWSAOVERLAPPED overlapped, LPWSAOVERLAPPED_COMPLETION_ROUTINE routine)
	{
		if (lv_awake && s != INVALID_SOCKET && !known(uint64_t(s)))
		{
			const lv::KeepsError keeps;
			describe_socket(s, false, to, length); // "udp 239.1.1.1:5000": where it sends to
		}
		LV_CALL(aWSASendTo, s);
		return real<decltype(&WSASendTo)>(aWSASendTo)(s, buffers, count, sent, flags, to, length, overlapped, routine);
	}

	int WSAAPI hook_WSARecvFrom(SOCKET s, LPWSABUF buffers, DWORD count, LPDWORD received, LPDWORD flags, sockaddr* from, LPINT length,
		LPWSAOVERLAPPED overlapped, LPWSAOVERLAPPED_COMPLETION_ROUTINE routine)
	{
		note_socket(s);
		LV_CALL(aWSARecvFrom, s);
		return real<decltype(&WSARecvFrom)>(aWSARecvFrom)(s, buffers, count, received, flags, from, length, overlapped, routine);
	}

	int WSAAPI hook_select(int n, fd_set* read, fd_set* write, fd_set* except, const timeval* timeout)
	{
		const SOCKET first = read && read->fd_count ? read->fd_array[0] : 0;
		if (first)
			note_socket(first); // connected before a viewer was there: not named then
		LV_CALL(aSelect, first);
		const int ready = real<decltype(&select)>(aSelect)(n, read, write, except, timeout);
		call_.ended = ready > 0 ? lv::kWaitSignalled : ready == 0 ? lv::kWaitTimeout : lv::kWaitFailed;
		// The sockets left are the ready ones. Another thread's write makes one ready to read, not to write (nor the set for
		// errors): without one to read it is not said whose (the call's own object was the first one to read, not ready).
		call_.by = ready > 0 && read && read->fd_count ? read->fd_array[0] : lv::kNoObject;
		return ready;
	}

	int WSAAPI hook_WSAPoll(LPWSAPOLLFD fds, ULONG count, INT ms)
	{
		const SOCKET first = count && fds ? fds[0].fd : 0;
		if (first)
			note_socket(first);
		LV_CALL(aWSAPoll, first);
		const int ready = real<decltype(&WSAPoll)>(aWSAPoll)(fds, count, ms);
		call_.ended = ready > 0 ? lv::kWaitSignalled : ready == 0 ? lv::kWaitTimeout : lv::kWaitFailed;
		call_.by = lv::kNoObject;
		for (ULONG i = 0; ready > 0 && i < count; ++i)
			if (fds[i].revents & (POLLRDNORM | POLLRDBAND)) // as in select: ready to read
			{
				call_.by = fds[i].fd;
				break;
			}
		return ready;
	}

	BOOL WINAPI hook_GetMessageW(LPMSG msg, HWND window, UINT first, UINT last)
	{
		LV_CALL(aGetMessageW, window);
		return real<decltype(&GetMessageW)>(aGetMessageW)(msg, window, first, last);
	}

	BOOL WINAPI hook_GetMessageA(LPMSG msg, HWND window, UINT first, UINT last)
	{
		LV_CALL(aGetMessageA, window);
		return real<decltype(&GetMessageA)>(aGetMessageA)(msg, window, first, last);
	}

	DWORD WINAPI hook_MsgWaitForMultipleObjects(DWORD count, const HANDLE* handles, BOOL all, DWORD ms, DWORD mask)
	{
		LV_CALL(aMsgWaitForMultipleObjects, count && handles ? handles[0] : nullptr);
		const WaitedOn on(call_, count, handles, all, ms);
		return waited(call_, real<decltype(&MsgWaitForMultipleObjects)>(aMsgWaitForMultipleObjects)(count, handles, all, ms, mask), &on, true);
	}

	DWORD WINAPI hook_MsgWaitForMultipleObjectsEx(DWORD count, const HANDLE* handles, DWORD ms, DWORD mask, DWORD flags)
	{
		LV_CALL(aMsgWaitForMultipleObjectsEx, count && handles ? handles[0] : nullptr);
		const WaitedOn on(call_, count, handles, flags & MWMO_WAITALL, ms);
		return waited(call_, real<decltype(&MsgWaitForMultipleObjectsEx)>(aMsgWaitForMultipleObjectsEx)(count, handles, ms, mask, flags), &on, true);
	}

	// Signals: what wakes up a waiting thread. The object is what the waiter waits on (the same
	// handle, condition variable or address), or the window for posted messages.
	BOOL WINAPI hook_SetEvent(HANDLE h)
	{
		LV_SIGNAL(aSetEvent, h, lv::Thin::MayWake);
		const BOOL ok = real<decltype(&SetEvent)>(aSetEvent)(h);
		call_.failed = !ok;
		return ok;
	}

	// "timer every 50 ms", "timer once in 200 ms", "timer once at a set time" (due: 100 ns units, negative: from now).
	void name_timer(HANDLE timer, const LARGE_INTEGER* due, LONG period)
	{
		const DWORD error = GetLastError();
		wchar_t text[64];
		if (period > 0)
			swprintf_s(text, L"timer every %ld ms", period);
		else if (due && due->QuadPart < 0)
			swprintf_s(text, L"timer once in %lld ms", -due->QuadPart / 10000);
		else
			wcscpy_s(text, L"timer once at a set time");
		set_handle(uint64_t(timer), lv::kHandleTimer, text); // set again: named anew (the naming log keeps the earlier name)
		SetLastError(error);
	}

	// Setting a timer and naming it at once: two threads setting one timer named it in the other order.
	// A lock per timer, nearly: with one for all, threads that set their own timers waited for each other's calls into Windows.
	struct alignas(64) TimerLock // a cache line each: handles made one after another have locks next to each other
	{
		SRWLOCK lock;
	};
	TimerLock g_timer_locks[64]; // zeros: SRWLOCK_INIT
	SRWLOCK* timer_lock(HANDLE timer)
	{
		return &g_timer_locks[(reinterpret_cast<uint64_t>(timer) >> 2) % _countof(g_timer_locks)].lock;
	}

	BOOL WINAPI hook_SetWaitableTimer(HANDLE timer, const LARGE_INTEGER* due, LONG period, PTIMERAPCROUTINE routine, LPVOID argument, BOOL resume)
	{
		SRWLOCK* const lock = timer_lock(timer);
		AcquireSRWLockExclusive(lock);
		const BOOL ok = real<decltype(&SetWaitableTimer)>(aSetWaitableTimer)(timer, due, period, routine, argument, resume);
		if (ok)
			name_timer(timer, due, period);
		const DWORD error = GetLastError();
		ReleaseSRWLockExclusive(lock);
		SetLastError(error);
		return ok;
	}

	BOOL WINAPI hook_SetWaitableTimerEx(HANDLE timer, const LARGE_INTEGER* due, LONG period, PTIMERAPCROUTINE routine, LPVOID argument,
		PREASON_CONTEXT reason, ULONG delay)
	{
		SRWLOCK* const lock = timer_lock(timer);
		AcquireSRWLockExclusive(lock);
		const BOOL ok = real<decltype(&SetWaitableTimerEx)>(aSetWaitableTimerEx)(timer, due, period, routine, argument, reason, delay);
		if (ok)
			name_timer(timer, due, period);
		const DWORD error = GetLastError();
		ReleaseSRWLockExclusive(lock);
		SetLastError(error);
		return ok;
	}

	DWORD WINAPI hook_SignalObjectAndWait(HANDLE signal, HANDLE wait, DWORD ms, BOOL alertable)
	{
		{
			LV_CALL(aSignalObjectAndWaitSignal, signal); // over before the wait starts: one call at a time on this hook's sp
		}
		LV_CALL(aSignalObjectAndWait, wait);
		const DWORD result = waited(call_, real<decltype(&SignalObjectAndWait)>(aSignalObjectAndWait)(signal, wait, ms, alertable));
		// Failed before signalling (a mutex not the caller's, a full semaphore, a bad handle): the signal part just
		// recorded did not happen; the viewer drops it at this exit.
		call_.failed = result == WAIT_FAILED;
		return result;
	}

	// APCs queued through the hook and not run yet: the program's function and data, the thread they wait in, and the
	// token both calls are recorded with. A fixed table (no heap): an APC whose thread ends first never runs, its place is
	// freed when that thread ends (lv::os_thread_ends); the table full: queued as it is, not linked.
	struct PendingApc
	{
		uint64_t token; // 0: free
		PAPCFUNC function;
		ULONG_PTR data;
		DWORD thread;
	};
	constexpr unsigned kPendingApcs = 4096; // power of two; the APC's parameter is token << 12 | place
	PendingApc g_pending_apcs[kPendingApcs];
	unsigned g_pending_count; // under g_pending_lock
	SRWLOCK g_pending_lock = SRWLOCK_INIT;
	std::atomic<uint64_t> g_apc_tokens{ 0 };

	// Runs in the target thread's alertable wait instead of the program's APC: notes which one runs, then runs it.
	void CALLBACK run_queued_apc(ULONG_PTR parameter)
	{
		PendingApc apc = {};
		AcquireSRWLockExclusive(&g_pending_lock);
		PendingApc& at = g_pending_apcs[parameter & (kPendingApcs - 1)];
		if (at.token == parameter >> 12)
		{
			apc = at;
			at.token = 0;
			--g_pending_count;
		}
		ReleaseSRWLockExclusive(&g_pending_lock);
		if (!apc.token)
			return; // freed as its thread ended (it runs in that thread's detach code): not the program's any more
		{
			LV_CALL(aQueueUserAPCRuns, apc.token); // over before the APC runs: not a frame around it
		}
		apc.function(apc.data);
	}

	DWORD WINAPI hook_QueueUserAPC(PAPCFUNC function, HANDLE thread, ULONG_PTR data)
	{
		if (!lv_awake)
			return real<decltype(&QueueUserAPC)>(aQueueUserAPC)(function, thread, data); // nobody to link it for
		// Only to a thread of this process (the function's address means nothing in another one), whose id is known.
		const DWORD error = GetLastError();
		const DWORD target = function && GetProcessIdOfThread(thread) == GetCurrentProcessId() ? GetThreadId(thread) : 0;
		uint64_t token = 0;
		unsigned place = 0;
		if (target)
		{
			AcquireSRWLockExclusive(&g_pending_lock);
			if (g_pending_count < kPendingApcs / 2) // places free near each one's home
			{
				token = g_apc_tokens.fetch_add(1, std::memory_order_relaxed) + 1;
				for (place = static_cast<unsigned>(token) & (kPendingApcs - 1); g_pending_apcs[place].token; place = (place + 1) & (kPendingApcs - 1))
					;
				g_pending_apcs[place] = { token, function, data, target };
				++g_pending_count;
			}
			ReleaseSRWLockExclusive(&g_pending_lock);
		}
		SetLastError(error);
		if (!token)
		{
			LV_CALL(aQueueUserAPC, 0); // no token: queued as it is (not linked)
			return real<decltype(&QueueUserAPC)>(aQueueUserAPC)(function, thread, data);
		}
		DWORD queued;
		{
			LV_CALL(aQueueUserAPC, token);
			queued = real<decltype(&QueueUserAPC)>(aQueueUserAPC)(run_queued_apc, thread, ULONG_PTR(token << 12 | place));
		}
		if (!queued)
		{
			const DWORD failed = GetLastError();
			AcquireSRWLockExclusive(&g_pending_lock);
			if (g_pending_apcs[place].token == token)
			{
				g_pending_apcs[place].token = 0;
				--g_pending_count;
			}
			ReleaseSRWLockExclusive(&g_pending_lock);
			SetLastError(failed);
		}
		return queued;
	}

	// The callee address of the signal part of SignalObjectAndWait: a variable's (a function could be folded with another).
	char g_signal_part;
	// ... and of an APC's start (aQueueUserAPCRuns).
	char g_apc_part;
	// ... and of a thread pool callback's start (aPoolCallbackRuns).
	char g_pool_part;

	// ---- The Windows thread pool ------------------------------------------------------------
	//
	// A callback given to the pool runs through the runtime (pool_run_*): it notes the token of the submit whose run this is,
	// calls the program's callback, then notes that it is over (token 0: a callback not recorded, muted or in a library, did
	// not leave the mark to the next one that is). Nothing of the program's changes: a callback with what it was given, in the
	// order the pool gives it; nothing waits for the runtime but a short lock (none for a work object's
	// submits and runs). The tables are fixed (no heap); full, the work is given to the pool as it is (not linked).
	//
	// A work object (CreateThreadpoolWork) gets the wrapper as its function, its data stays the program's (the pool hands it
	// to a cleanup group's cancel callback too), and the wrapper finds the program's function by the PTP_WORK, which it is
	// given. Its entry is never freed: when the pool has freed a work object (after its close, once its callbacks are over:
	// not known here, a callback can run long after its close, submitted from code without the hooks or disassociated) its
	// address can come back for a new one, which takes the entry. The pool runs one object's callbacks in the order they
	// were submitted: its runs take the tokens of its submits in their order (two that run at once may take each other's
	// token, both from that object's submitters). Submits of one object made at the same time (two threads) may reach the
	// pool in the other order: their runs get no token (no link rather than the wrong one), nor a run while all submits seen
	// have run. A submit not seen (code without the hooks) before one seen is not known: its run takes that one's token, and
	// that one's run none (the link is to a submitter of the object, not the one).
	//
	// A callback run once (TrySubmitThreadpoolCallback, QueueUserWorkItem) gets a place with the program's function and data
	// as its data; the place is freed when it runs (what it needs is copied first), or when the submit failed, or when its
	// cleanup group's members were closed after its submit returned (cancelled there, it never runs; none of them starts
	// after that call). One whose
	// cleanup group has a cancel callback is given as it is (that callback would get the place for the program's data), as
	// one with a finalization callback.
	struct PoolWork
	{
		std::atomic<void*> work; // the PTP_WORK (null: a free entry)
		void* function; // the program's callback
		uint32_t serial; // changes each time a work object takes the entry: its tokens are not an earlier one's
		std::atomic<uint64_t> submits, runs;
		std::atomic<uint64_t> busy;      // submits on their way to the pool now (the low 32 bits); above them the serial
		std::atomic<uint64_t> unordered; // runs of submits up to this one get no token (submits made at the same time)
		std::atomic<bool> overlap;       // two submits at the same time: no token until they are all through
	};
	constexpr unsigned kPoolWorks = 8192; // power of two
	constexpr unsigned kPoolWorksUsed = kPoolWorks / 4 * 3; // at most (a search ends soon)
	PoolWork g_works[kPoolWorks];
	unsigned g_works_used; // entries and places reserved for objects being made, under g_pool_lock

	struct PoolOnce
	{
		void* function;
		void* data;
		void* group;  // its cleanup group (null: none)
		uint64_t submitted; // when its submit had returned (g_once_seq; 0: not yet): only then a member of its group for sure
		uint32_t serial;
		bool used;
	};
	constexpr unsigned kPoolOnce = 4096; // power of two
	PoolOnce g_once[kPoolOnce];
	unsigned g_once_used;  // under g_pool_lock
	unsigned g_once_next;  // where the search for a free place starts
	uint64_t g_once_seq;   // a counter for `submitted`, under g_pool_lock
	SRWLOCK g_pool_lock = SRWLOCK_INIT;

	unsigned pool_slot_of(const void* work)
	{
		return static_cast<unsigned>((reinterpret_cast<uint64_t>(work) * 0x9E3779B97F4A7C15ull) >> 40) & (kPoolWorks - 1);
	}

	// A token: place (work objects first, then the callbacks run once), serial and the submit's number (its run gets the same).
	uint64_t pool_token(unsigned place, uint32_t serial, uint64_t n)
	{
		return uint64_t(place + 1) << 48 | uint64_t(serial & 0xFFFF) << 32 | uint32_t(n);
	}

	// A work object's entry (null: not wrapped). Without a lock: an entry stays where it is and is never freed, and a new
	// object takes one over only after the pool has freed the one before. With the lock every submit and run of all threads
	// went through it, also without a viewer.
	PoolWork* pool_find(const void* work)
	{
		for (unsigned i = pool_slot_of(work);; i = (i + 1) & (kPoolWorks - 1))
		{
			const void* there = g_works[i].work.load(std::memory_order_acquire);
			if (!there || there == work)
				return there ? &g_works[i] : nullptr;
		}
	}

	// The run of a work object's submit: the token of the next submit, 0 if none can be told.
	uint64_t pool_work_run(PoolWork& w)
	{
		uint64_t runs = w.runs.load(std::memory_order_relaxed);
		do
			if (runs >= w.submits.load(std::memory_order_seq_cst))
				return 0; // a submit not seen (code without the hooks): the next ones' tokens stay theirs
		while (!w.runs.compare_exchange_weak(runs, runs + 1, std::memory_order_relaxed));
		const uint64_t n = runs + 1;
		if (w.overlap.load(std::memory_order_seq_cst) || n <= w.unordered.load(std::memory_order_seq_cst))
			return 0;
		return pool_token(static_cast<unsigned>(&w - g_works), w.serial, n);
	}

	void pool_mark(uint64_t token)
	{
		if (!lv_awake)
			return;
		const lv::KeepsError keeps;
		lv::os_mark(g_real[aPoolCallbackRuns], token, _AddressOfReturnAddress());
	}

	void CALLBACK pool_run_work(PTP_CALLBACK_INSTANCE instance, PVOID data, PTP_WORK work)
	{
		PoolWork* w = pool_find(work); // always: its entry stays until the pool frees it and makes a new one there
		if (!w)
			return;
		void* const function = w->function; // (before the callback: it can close the object)
		pool_mark(pool_work_run(*w));
		reinterpret_cast<PTP_WORK_CALLBACK>(function)(instance, data, work);
		pool_mark(0);
	}

	// A callback run once: its place is freed before it runs (what it needs is copied).
	uint64_t pool_run_once(PVOID place_data, void*& function, void*& data)
	{
		PoolOnce& p = *static_cast<PoolOnce*>(place_data);
		const unsigned place = static_cast<unsigned>(&p - g_once);
		function = p.function;
		data = p.data;
		const uint64_t token = pool_token(kPoolWorks + place, p.serial, 1);
		const lv::KeepsError keeps;
		AcquireSRWLockExclusive(&g_pool_lock);
		p.used = false;
		--g_once_used;
		ReleaseSRWLockExclusive(&g_pool_lock);
		return token;
	}

	void CALLBACK pool_run_simple(PTP_CALLBACK_INSTANCE instance, PVOID context)
	{
		void *function, *data;
		pool_mark(pool_run_once(context, function, data));
		reinterpret_cast<PTP_SIMPLE_CALLBACK>(function)(instance, data);
		pool_mark(0);
	}

	DWORD WINAPI pool_run_item(PVOID context)
	{
		void *function, *data;
		pool_mark(pool_run_once(context, function, data));
		const DWORD result = reinterpret_cast<LPTHREAD_START_ROUTINE>(function)(data);
		pool_mark(0);
		return result;
	}

	// A place for a callback run once (kPoolOnce: none; at most half the table is used, so that a search ends soon).
	unsigned pool_once_take(void* function, void* data, void* group)
	{
		AcquireSRWLockExclusive(&g_pool_lock);
		unsigned place = kPoolOnce;
		if (g_once_used < kPoolOnce / 2)
		{
			place = g_once_next;
			while (g_once[place].used)
				place = (place + 1) & (kPoolOnce - 1);
			g_once_next = (place + 1) & (kPoolOnce - 1);
			PoolOnce& p = g_once[place];
			p.function = function;
			p.data = data;
			p.group = group;
			p.submitted = 0;
			++p.serial;
			p.used = true;
			++g_once_used;
		}
		ReleaseSRWLockExclusive(&g_pool_lock);
		return place;
	}

	void pool_once_free(unsigned place)
	{
		AcquireSRWLockExclusive(&g_pool_lock);
		g_once[place].used = false;
		--g_once_used;
		ReleaseSRWLockExclusive(&g_pool_lock);
	}

	PTP_WORK WINAPI hook_CreateThreadpoolWork(PTP_WORK_CALLBACK function, PVOID data, PTP_CALLBACK_ENVIRON environment)
	{
		bool room = false;
		if (function)
		{
			const lv::KeepsError keeps;
			AcquireSRWLockExclusive(&g_pool_lock);
			room = g_works_used < kPoolWorksUsed;
			g_works_used += room; // reserved: the object's address is known once it is made
			ReleaseSRWLockExclusive(&g_pool_lock);
		}
		if (!room)
			return real<decltype(&CreateThreadpoolWork)>(aCreateThreadpoolWork)(function, data, environment);
		PTP_WORK work = real<decltype(&CreateThreadpoolWork)>(aCreateThreadpoolWork)(pool_run_work, data, environment);
		const lv::KeepsError keeps;
		AcquireSRWLockExclusive(&g_pool_lock);
		unsigned i = work ? pool_slot_of(work) : 0;
		while (work && g_works[i].work && g_works[i].work != work)
			i = (i + 1) & (kPoolWorks - 1);
		if (!work || g_works[i].work == work)
			--g_works_used; // failed, or an earlier object's entry (the pool freed that one): taken over
		if (work)
		{
			// No callback of it can run before the program has it (submitted); one of the object before at this address
			// cannot run any more (the pool freed it).
			PoolWork& w = g_works[i];
			w.function = function;
			++w.serial;
			w.submits.store(0, std::memory_order_relaxed);
			w.runs.store(0, std::memory_order_relaxed);
			w.busy.store(uint64_t(w.serial) << 32, std::memory_order_relaxed);
			w.unordered.store(0, std::memory_order_relaxed);
			w.overlap.store(false, std::memory_order_relaxed);
			w.work.store(work, std::memory_order_release); // last: a search finds it whole
		}
		ReleaseSRWLockExclusive(&g_pool_lock);
		return work;
	}

	// After the submit, the object may be gone and another at its address (its callback closed it): the serial tells, in one
	// step with the count of those on their way.
	VOID WINAPI hook_SubmitThreadpoolWork(PTP_WORK work)
	{
		uint64_t token = 0;
		PoolWork* const w = pool_find(work);
		uint32_t serial = 0;
		if (w)
		{
			const uint64_t busy = w->busy.fetch_add(1, std::memory_order_seq_cst);
			serial = static_cast<uint32_t>(busy >> 32);
			if (static_cast<uint32_t>(busy) != 0)
				w->overlap.store(true, std::memory_order_seq_cst); // before its token: a run of either sees it
			token = pool_token(static_cast<unsigned>(w - g_works), serial, w->submits.fetch_add(1, std::memory_order_seq_cst) + 1);
		}
		{
			LV_CALL(aSubmitThreadpoolWork, token);
			real<decltype(&SubmitThreadpoolWork)>(aSubmitThreadpoolWork)(work);
		}
		if (!w)
			return;
		uint64_t busy = w->busy.load(std::memory_order_relaxed);
		do
			if (static_cast<uint32_t>(busy >> 32) != serial)
				return; // another object's now
		while (!w->busy.compare_exchange_weak(busy, busy - 1, std::memory_order_seq_cst));
		if (static_cast<uint32_t>(busy) != 1 || !w->overlap.load(std::memory_order_seq_cst))
			return;
		// The last of submits made at the same time through: theirs get no token, later ones do again. Under the lock: no
		// other object takes the entry over meanwhile.
		const lv::KeepsError keeps;
		AcquireSRWLockShared(&g_pool_lock);
		if (w->serial == serial)
		{
			const uint64_t submits = w->submits.load(std::memory_order_seq_cst);
			uint64_t unordered = w->unordered.load(std::memory_order_relaxed);
			while (unordered < submits && !w->unordered.compare_exchange_weak(unordered, submits, std::memory_order_seq_cst))
			{
			}
			w->overlap.store(false, std::memory_order_seq_cst);
		}
		ReleaseSRWLockShared(&g_pool_lock);
	}

	// Callbacks cancelled run never: their submits are taken back (the runs go on with the next submit's token; one submitted
	// meanwhile gets none).
	VOID WINAPI hook_WaitForThreadpoolWorkCallbacks(PTP_WORK work, BOOL cancel)
	{
		real<decltype(&WaitForThreadpoolWorkCallbacks)>(aWaitForThreadpoolWorkCallbacks)(work, cancel);
		if (!cancel)
			return;
		if (PoolWork* w = pool_find(work))
		{
			const uint64_t submits = w->submits.load(std::memory_order_seq_cst);
			uint64_t runs = w->runs.load(std::memory_order_relaxed);
			while (runs < submits && !w->runs.compare_exchange_weak(runs, submits, std::memory_order_relaxed))
			{
			}
		}
	}

	// A callback run once is wrapped unless its environment has a cleanup group's cancel callback or a finalization callback
	// (they get the program's data). Its layout: TP_CALLBACK_ENVIRON_V3, winnt.h, which the inline functions that set it use.
	bool pool_once_wraps(PTP_CALLBACK_ENVIRON environment)
	{
		return !environment || !environment->CleanupGroupCancelCallback && !environment->FinalizationCallback;
	}

	// A submit has returned: the callback is its group's member now, if it did not run already (its place free, perhaps
	// another's: the serial tells).
	void pool_once_submitted(unsigned place, uint32_t serial)
	{
		AcquireSRWLockExclusive(&g_pool_lock);
		PoolOnce& p = g_once[place];
		if (p.used && p.serial == serial && p.group)
			p.submitted = ++g_once_seq;
		ReleaseSRWLockExclusive(&g_pool_lock);
	}

	// A cleanup group's members closed: their callbacks are over or cancelled (never to run), none starts any more. The
	// places of its callbacks run once that did not run are freed: those submitted before this call (members then for
	// sure). One whose submit returned only meanwhile stays (cancelled, its place is not used again: not linked, no harm).
	VOID WINAPI hook_CloseThreadpoolCleanupGroupMembers(PTP_CLEANUP_GROUP group, BOOL cancel, PVOID data)
	{
		uint64_t before;
		{
			const lv::KeepsError keeps;
			AcquireSRWLockShared(&g_pool_lock);
			before = g_once_seq;
			ReleaseSRWLockShared(&g_pool_lock);
		}
		real<decltype(&CloseThreadpoolCleanupGroupMembers)>(aCloseThreadpoolCleanupGroupMembers)(group, cancel, data);
		const lv::KeepsError keeps;
		AcquireSRWLockExclusive(&g_pool_lock);
		for (unsigned i = 0; g_once_used && i < kPoolOnce; ++i)
			if (g_once[i].used && g_once[i].group == group && g_once[i].submitted != 0 && g_once[i].submitted <= before)
			{
				g_once[i].used = false;
				--g_once_used;
			}
		ReleaseSRWLockExclusive(&g_pool_lock);
	}

	BOOL WINAPI hook_TrySubmitThreadpoolCallback(PTP_SIMPLE_CALLBACK function, PVOID data, PTP_CALLBACK_ENVIRON environment)
	{
		unsigned place = kPoolOnce;
		uint32_t serial = 0;
		if (lv_awake && function && pool_once_wraps(environment)) // (asleep: given to the pool as it is)
		{
			const lv::KeepsError keeps;
			place = pool_once_take(function, data, environment ? environment->CleanupGroup : nullptr);
			if (place != kPoolOnce)
				serial = g_once[place].serial; // its own until it runs
		}
		LV_CALL(aTrySubmitThreadpoolCallback, place == kPoolOnce ? 0 : pool_token(kPoolWorks + place, serial, 1));
		const BOOL ok = place == kPoolOnce ? real<decltype(&TrySubmitThreadpoolCallback)>(aTrySubmitThreadpoolCallback)(function, data, environment)
			: real<decltype(&TrySubmitThreadpoolCallback)>(aTrySubmitThreadpoolCallback)(pool_run_simple, &g_once[place], environment);
		if (place != kPoolOnce)
		{
			const lv::KeepsError keeps;
			if (!ok)
				pool_once_free(place);
			else if (environment && environment->CleanupGroup)
				pool_once_submitted(place, serial);
		}
		call_.failed = !ok;
		return ok;
	}

	BOOL WINAPI hook_QueueUserWorkItem(LPTHREAD_START_ROUTINE function, PVOID data, ULONG flags)
	{
		unsigned place = kPoolOnce;
		if (lv_awake && function)
		{
			const lv::KeepsError keeps;
			place = pool_once_take(function, data, nullptr);
		}
		LV_CALL(aQueueUserWorkItem, place == kPoolOnce ? 0 : pool_token(kPoolWorks + place, g_once[place].serial, 1));
		const BOOL ok = place == kPoolOnce ? real<decltype(&QueueUserWorkItem)>(aQueueUserWorkItem)(function, data, flags)
			: real<decltype(&QueueUserWorkItem)>(aQueueUserWorkItem)(pool_run_item, &g_once[place], flags);
		if (!ok && place != kPoolOnce)
		{
			const lv::KeepsError keeps;
			pool_once_free(place);
		}
		call_.failed = !ok;
		return ok;
	}

	// ---- Mutexes: named when made or opened --------------------------------------------------

	// owned: made with its creator as its owner (bInitialOwner, CREATE_MUTEX_INITIAL_OWNER), and not one that existed (then it
	// is only opened): named, but not as a mutex. No event says its creator holds it, and a wait of the creator's on it
	// later counts once where it holds it twice: its owner would not be told right (the reader takes it as any object).
	void name_mutex(HANDLE h, const wchar_t* name, bool owned = false)
	{
		if (!h)
			return;
		const lv::KeepsError keeps; // a mutex opened that existed: ERROR_ALREADY_EXISTS, which the program may look at
		owned = owned && GetLastError() != ERROR_ALREADY_EXISTS;
		wchar_t text[112];
		if (name && *name)
			swprintf_s(text, L"mutex %.100s", name);
		else
			wcscpy_s(text, L"mutex");
		set_handle(uint64_t(h), owned ? lv::kHandleUnknown : lv::kHandleMutex, text);
	}

	void name_mutex(HANDLE h, const char* name, bool owned = false)
	{
		if (!h)
			return;
		const lv::KeepsError keeps; // before the conversion, which sets an error of its own (a name too long)
		wchar_t wide[104] = {};
		if (name && *name && !MultiByteToWideChar(CP_ACP, 0, name, -1, wide, _countof(wide) - 1))
			wide[0] = 0; // a name too long: "mutex"
		SetLastError(keeps.error);
		name_mutex(h, wide, owned);
	}

	HANDLE WINAPI hook_CreateMutexW(LPSECURITY_ATTRIBUTES sa, BOOL owned, LPCWSTR name)
	{
		const HANDLE h = real<decltype(&CreateMutexW)>(aCreateMutexW)(sa, owned, name);
		name_mutex(h, name, owned != FALSE);
		return h;
	}

	HANDLE WINAPI hook_CreateMutexA(LPSECURITY_ATTRIBUTES sa, BOOL owned, LPCSTR name)
	{
		const HANDLE h = real<decltype(&CreateMutexA)>(aCreateMutexA)(sa, owned, name);
		name_mutex(h, name, owned != FALSE);
		return h;
	}

	HANDLE WINAPI hook_CreateMutexExW(LPSECURITY_ATTRIBUTES sa, LPCWSTR name, DWORD flags, DWORD access)
	{
		const HANDLE h = real<decltype(&CreateMutexExW)>(aCreateMutexExW)(sa, name, flags, access);
		name_mutex(h, name, (flags & CREATE_MUTEX_INITIAL_OWNER) != 0);
		return h;
	}

	HANDLE WINAPI hook_CreateMutexExA(LPSECURITY_ATTRIBUTES sa, LPCSTR name, DWORD flags, DWORD access)
	{
		const HANDLE h = real<decltype(&CreateMutexExA)>(aCreateMutexExA)(sa, name, flags, access);
		name_mutex(h, name, (flags & CREATE_MUTEX_INITIAL_OWNER) != 0);
		return h;
	}

	HANDLE WINAPI hook_OpenMutexW(DWORD access, BOOL inherit, LPCWSTR name)
	{
		const HANDLE h = real<decltype(&OpenMutexW)>(aOpenMutexW)(access, inherit, name);
		name_mutex(h, name);
		return h;
	}

	HANDLE WINAPI hook_OpenMutexA(DWORD access, BOOL inherit, LPCSTR name)
	{
		const HANDLE h = real<decltype(&OpenMutexA)>(aOpenMutexA)(access, inherit, name);
		name_mutex(h, name);
		return h;
	}

	BOOL WINAPI hook_ReleaseMutex(HANDLE h)
	{
		LV_CALL(aReleaseMutex, h);
		const BOOL ok = real<decltype(&ReleaseMutex)>(aReleaseMutex)(h); // not the owner's: fails, no waiter gets it
		call_.failed = !ok;
		return ok;
	}

	VOID WINAPI hook_ReleaseMutexWhenCallbackReturns(PTP_CALLBACK_INSTANCE instance, HANDLE h)
	{
		LV_CALL(aReleaseMutexWhenCallbackReturns, h);
		real<decltype(&ReleaseMutexWhenCallbackReturns)>(aReleaseMutexWhenCallbackReturns)(instance, h);
	}

	BOOL WINAPI hook_ReleaseSemaphore(HANDLE h, LONG count, LPLONG previous)
	{
		LV_SIGNAL(aReleaseSemaphore, h, lv::Thin::MayWake);
		const BOOL ok = real<decltype(&ReleaseSemaphore)>(aReleaseSemaphore)(h, count, previous); // past its maximum: fails
		call_.failed = !ok;
		return ok;
	}

	void WINAPI hook_WakeConditionVariable(PCONDITION_VARIABLE cv)
	{
		LV_SIGNAL(aWakeConditionVariable, cv, cv->Ptr ? lv::Thin::MayWake : lv::Thin::WakesNoOne);
		real<decltype(&WakeConditionVariable)>(aWakeConditionVariable)(cv);
	}

	void WINAPI hook_WakeAllConditionVariable(PCONDITION_VARIABLE cv)
	{
		LV_SIGNAL(aWakeAllConditionVariable, cv, cv->Ptr ? lv::Thin::MayWake : lv::Thin::WakesNoOne);
		real<decltype(&WakeAllConditionVariable)>(aWakeAllConditionVariable)(cv);
	}

	using WakeByAddressFn = void(WINAPI*)(PVOID);
	void WINAPI hook_WakeByAddressSingle(PVOID address)
	{
		LV_SIGNAL(aWakeByAddressSingle, address, lv::Thin::MayWake);
		real<WakeByAddressFn>(aWakeByAddressSingle)(address);
	}

	void WINAPI hook_WakeByAddressAll(PVOID address)
	{
		LV_SIGNAL(aWakeByAddressAll, address, lv::Thin::MayWake);
		real<WakeByAddressFn>(aWakeByAddressAll)(address);
	}

	// Posts that failed (a port or window that is not there, a full message queue) woke no one: marked.
	BOOL WINAPI hook_PostQueuedCompletionStatus(HANDLE port, DWORD bytes, ULONG_PTR key, LPOVERLAPPED overlapped)
	{
		LV_SIGNAL(aPostQueuedCompletionStatus, port, lv::Thin::MayWake);
		const BOOL ok = real<decltype(&PostQueuedCompletionStatus)>(aPostQueuedCompletionStatus)(port, bytes, key, overlapped);
		call_.failed = !ok;
		return ok;
	}

	BOOL WINAPI hook_PostMessageW(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
	{
		LV_CALL(aPostMessageW, window);
		const BOOL ok = real<decltype(&PostMessageW)>(aPostMessageW)(window, message, wParam, lParam);
		call_.failed = !ok;
		return ok;
	}

	BOOL WINAPI hook_PostMessageA(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
	{
		LV_CALL(aPostMessageA, window);
		const BOOL ok = real<decltype(&PostMessageA)>(aPostMessageA)(window, message, wParam, lParam);
		call_.failed = !ok;
		return ok;
	}

	BOOL WINAPI hook_PostThreadMessageW(DWORD thread, UINT message, WPARAM wParam, LPARAM lParam)
	{
		LV_CALL(aPostThreadMessageW, thread);
		const BOOL ok = real<decltype(&PostThreadMessageW)>(aPostThreadMessageW)(thread, message, wParam, lParam);
		call_.failed = !ok;
		return ok;
	}

	// WinHTTP (signatures without winhttp.h): the request handle is the object.
	using WinHttpSendRequestFn = BOOL(WINAPI*)(void*, LPCWSTR, DWORD, LPVOID, DWORD, DWORD, DWORD_PTR);
	BOOL WINAPI hook_WinHttpSendRequest(void* request, LPCWSTR headers, DWORD headersLength, LPVOID data, DWORD dataLength, DWORD total, DWORD_PTR context)
	{
		note_request(request);
		LV_CALL(aWinHttpSendRequest, request);
		return real<WinHttpSendRequestFn>(aWinHttpSendRequest)(request, headers, headersLength, data, dataLength, total, context);
	}

	using WinHttpDataFn = BOOL(WINAPI*)(void*, LPVOID, DWORD, LPDWORD);
	BOOL WINAPI hook_WinHttpWriteData(void* request, LPVOID buffer, DWORD size, LPDWORD written)
	{
		note_request(request);
		LV_CALL(aWinHttpWriteData, request);
		return real<WinHttpDataFn>(aWinHttpWriteData)(request, buffer, size, written);
	}

	BOOL WINAPI hook_WinHttpReadData(void* request, LPVOID buffer, DWORD size, LPDWORD read)
	{
		note_request(request);
		LV_CALL(aWinHttpReadData, request);
		return real<WinHttpDataFn>(aWinHttpReadData)(request, buffer, size, read);
	}

	using WinHttpReceiveResponseFn = BOOL(WINAPI*)(void*, LPVOID);
	BOOL WINAPI hook_WinHttpReceiveResponse(void* request, LPVOID reserved)
	{
		note_request(request);
		LV_CALL(aWinHttpReceiveResponse, request);
		return real<WinHttpReceiveResponseFn>(aWinHttpReceiveResponse)(request, reserved);
	}

	using WinHttpQueryDataAvailableFn = BOOL(WINAPI*)(void*, LPDWORD);
	BOOL WINAPI hook_WinHttpQueryDataAvailable(void* request, LPDWORD available)
	{
		note_request(request);
		LV_CALL(aWinHttpQueryDataAvailable, request);
		return real<WinHttpQueryDataAvailableFn>(aWinHttpQueryDataAvailable)(request, available);
	}

	constexpr ApiDef g_apis[kApiCount] = {
		{ "CreateFileW", kKernel, lv::kOsOpen, hook_CreateFileW },
		{ "CreateFileA", kKernel, lv::kOsOpen, hook_CreateFileA },
		{ "ReadFile", kKernel, lv::kOsRead, hook_ReadFile },
		{ "WriteFile", kKernel, lv::kOsWrite, hook_WriteFile },
		{ "FlushFileBuffers", kKernel, lv::kOsFlush, hook_FlushFileBuffers },
		{ "DeviceIoControl", kKernel, lv::kOsControl, hook_DeviceIoControl },
		{ "WaitForSingleObject", kKernel, lv::kOsWait, hook_WaitForSingleObject },
		{ "WaitForSingleObjectEx", kKernel, lv::kOsWait, hook_WaitForSingleObjectEx },
		{ "WaitForMultipleObjects", kKernel, lv::kOsWait, hook_WaitForMultipleObjects },
		{ "WaitForMultipleObjectsEx", kKernel, lv::kOsWait, hook_WaitForMultipleObjectsEx },
		{ "Sleep", kKernel, lv::kOsSleep, hook_Sleep },
		{ "SleepEx", kKernel, lv::kOsSleep, hook_SleepEx },
		{ "SleepConditionVariableSRW", kKernel, lv::kOsWait, hook_SleepConditionVariableSRW },
		{ "SleepConditionVariableCS", kKernel, lv::kOsWait, hook_SleepConditionVariableCS },
		{ "WaitOnAddress", kKernel, lv::kOsWait, hook_WaitOnAddress },
		{ "GetQueuedCompletionStatus", kKernel, lv::kOsPoll, hook_GetQueuedCompletionStatus },
		{ "GetQueuedCompletionStatusEx", kKernel, lv::kOsPoll, hook_GetQueuedCompletionStatusEx },
		{ "accept", kWinsock, lv::kOsAccept, hook_accept },
		{ "connect", kWinsock, lv::kOsConnect, hook_connect },
		{ "recv", kWinsock, lv::kOsRead, hook_recv },
		{ "send", kWinsock, lv::kOsWrite, hook_send },
		{ "recvfrom", kWinsock, lv::kOsRead, hook_recvfrom },
		{ "sendto", kWinsock, lv::kOsWrite, hook_sendto },
		{ "WSARecv", kWinsock, lv::kOsRead, hook_WSARecv },
		{ "WSASend", kWinsock, lv::kOsWrite, hook_WSASend },
		{ "select", kWinsock, lv::kOsPoll, hook_select },
		{ "WSAPoll", kWinsock, lv::kOsPoll, hook_WSAPoll },
		{ "GetMessageW", kUser, lv::kOsMessage, hook_GetMessageW },
		{ "GetMessageA", kUser, lv::kOsMessage, hook_GetMessageA },
		{ "MsgWaitForMultipleObjects", kUser, lv::kOsMessage, hook_MsgWaitForMultipleObjects },
		{ "MsgWaitForMultipleObjectsEx", kUser, lv::kOsMessage, hook_MsgWaitForMultipleObjectsEx },
		{ "SetEvent", kKernel, lv::kOsSignal, hook_SetEvent },
		{ "ReleaseSemaphore", kKernel, lv::kOsSignal, hook_ReleaseSemaphore },
		{ "WakeConditionVariable", kKernel, lv::kOsSignal, hook_WakeConditionVariable },
		{ "WakeAllConditionVariable", kKernel, lv::kOsSignal, hook_WakeAllConditionVariable },
		{ "WakeByAddressSingle", kKernel, lv::kOsSignal, hook_WakeByAddressSingle },
		{ "WakeByAddressAll", kKernel, lv::kOsSignal, hook_WakeByAddressAll },
		{ "PostQueuedCompletionStatus", kKernel, lv::kOsSignal, hook_PostQueuedCompletionStatus },
		{ "PostMessageW", kUser, lv::kOsSignal, hook_PostMessageW },
		{ "PostMessageA", kUser, lv::kOsSignal, hook_PostMessageA },
		{ "PostThreadMessageW", kUser, lv::kOsSignal, hook_PostThreadMessageW },
		{ "WinHttpSendRequest", kWinHttp, lv::kOsWrite, hook_WinHttpSendRequest },
		{ "WinHttpWriteData", kWinHttp, lv::kOsWrite, hook_WinHttpWriteData },
		{ "WinHttpReceiveResponse", kWinHttp, lv::kOsRead, hook_WinHttpReceiveResponse },
		{ "WinHttpQueryDataAvailable", kWinHttp, lv::kOsRead, hook_WinHttpQueryDataAvailable },
		{ "WinHttpReadData", kWinHttp, lv::kOsRead, hook_WinHttpReadData },
		{ "CreateFile2", kKernel, lv::kOsOpen, hook_CreateFile2 },
		{ "EnterCriticalSection", kKernel, lv::kOsLock, hook_EnterCriticalSection },
		{ "AcquireSRWLockExclusive", kKernel, lv::kOsLock, hook_AcquireSRWLockExclusive },
		{ "AcquireSRWLockShared", kKernel, lv::kOsLock, hook_AcquireSRWLockShared },
		{ "CloseHandle", kKernel, lv::OsKind(0), hook_CloseHandle },
		{ "closesocket", kWinsock, lv::OsKind(0), hook_closesocket },
		{ "GetProcAddress", kKernel, lv::OsKind(0), hook_GetProcAddress },
		{ "ReleaseSRWLockExclusive", kKernel, lv::OsKind(0), hook_ReleaseSRWLockExclusive },
		{ "listen", kWinsock, lv::OsKind(0), hook_listen },
		{ "CreateThread", kKernel, lv::kOsStart, hook_CreateThread },
		{ "WSASendTo", kWinsock, lv::kOsWrite, hook_WSASendTo },
		{ "WSARecvFrom", kWinsock, lv::kOsRead, hook_WSARecvFrom },
		{ "WSAAccept", kWinsock, lv::kOsAccept, hook_WSAAccept },
		{ "ReleaseMutex", kKernel, lv::kOsSignal, hook_ReleaseMutex },
		{ "SetWaitableTimer", kKernel, lv::OsKind(0), hook_SetWaitableTimer },
		{ "SetWaitableTimerEx", kKernel, lv::OsKind(0), hook_SetWaitableTimerEx },
		{ "SignalObjectAndWait", kKernel, lv::kOsWait, hook_SignalObjectAndWait },
		{ "SignalObjectAndWait (signal)", kSynthetic, lv::kOsSignal, nullptr },
		{ "QueueUserAPC", kKernel, lv::kOsSignal, hook_QueueUserAPC },
		{ "QueueUserAPC (runs)", kSynthetic, lv::kOsApcRun, nullptr },
		{ "SubmitThreadpoolWork", kKernel, lv::kOsSignal, hook_SubmitThreadpoolWork },
		{ "TrySubmitThreadpoolCallback", kKernel, lv::kOsSignal, hook_TrySubmitThreadpoolCallback },
		{ "QueueUserWorkItem", kKernel, lv::kOsSignal, hook_QueueUserWorkItem },
		{ "thread pool callback (runs)", kSynthetic, lv::kOsPoolRun, nullptr },
		{ "CreateThreadpoolWork", kKernel, lv::OsKind(0), hook_CreateThreadpoolWork },
		{ "WaitForThreadpoolWorkCallbacks", kKernel, lv::OsKind(0), hook_WaitForThreadpoolWorkCallbacks },
		{ "CloseThreadpoolCleanupGroupMembers", kKernel, lv::OsKind(0), hook_CloseThreadpoolCleanupGroupMembers },
		{ "ReleaseMutexWhenCallbackReturns", kKernel, lv::kOsSignal, hook_ReleaseMutexWhenCallbackReturns },
		{ "CreateMutexW", kKernel, lv::OsKind(0), hook_CreateMutexW },
		{ "CreateMutexA", kKernel, lv::OsKind(0), hook_CreateMutexA },
		{ "CreateMutexExW", kKernel, lv::OsKind(0), hook_CreateMutexExW },
		{ "CreateMutexExA", kKernel, lv::OsKind(0), hook_CreateMutexExA },
		{ "OpenMutexW", kKernel, lv::OsKind(0), hook_OpenMutexW },
		{ "OpenMutexA", kKernel, lv::OsKind(0), hook_OpenMutexA },
	};

	// ---- Import table patching --------------------------------------------------------------

	HINSTANCE g_runtime;
	SRWLOCK g_patch_lock = SRWLOCK_INIT;
	wchar_t g_exe_dir[MAX_PATH];

	// The addresses an import of an API can point to: its export in kernel32 and in kernelbase (API sets resolve there), or
	// in ws2_32 / user32 / winhttp while these are loaded; null: not there. Each has its own place, g_targets[api][n]:
	// hook_for looks them up while a DLL that loads fills in its own (they were in a list without gaps: the entries after
	// it moved, and a GetProcAddress at that moment could get another function's hook).
	void* g_targets[kApiCount][2];

	// The place of a counted API in the block's API table (lv::kMaxOsApis places): counted ones only, in g_apis' order
	// (the bookkeeping hooks, kind 0, took places of their own that stayed empty: 59 of 64 were taken).
	constexpr unsigned os_api_place(int api)
	{
		unsigned place = 0;
		for (int i = 0; i < api; ++i)
			place += g_apis[i].kind != 0;
		return place;
	}
	static_assert(os_api_place(kApiCount) <= lv::kMaxOsApis, "more counted OS APIs than the block's table has places");

	// The signals whose hooks use LV_SIGNAL. Not the others: a mutex's release tells its owner, an APC's and a pool
	// submit's token belongs to one run.
	constexpr bool thin_signal(int api)
	{
		return api == aSetEvent || api == aReleaseSemaphore || api == aWakeConditionVariable || api == aWakeAllConditionVariable ||
			api == aWakeByAddressSingle || api == aWakeByAddressAll || api == aPostQueuedCompletionStatus;
	}

	// Tells the reader the address and kind of a counted API (its calls' callee).
	void publish_api(int i)
	{
		if (!g_os || g_apis[i].kind == 0)
			return;
		lv::OsApi& api = reinterpret_cast<lv::OsApi*>(g_os + 1)[os_api_place(i)];
		api.kind = g_apis[i].kind;
		api.flags = thin_signal(i) ? lv::kOsApiThin : 0;
		strcpy_s(api.name, g_apis[i].name);
		std::atomic_ref<uint64_t>(api.address).store(uint64_t(g_real[i]), std::memory_order_release);
	}

	void set_target(int api, int n, void* address)
	{
		std::atomic_ref<void*>(g_targets[api][n]).store(address, std::memory_order_release);
	}

	void collect_targets()
	{
		const HMODULE kernel32 = GetModuleHandleW(L"kernel32.dll"), kernelbase = GetModuleHandleW(L"kernelbase.dll");
		const HMODULE ws2 = GetModuleHandleW(L"ws2_32.dll"), user32 = GetModuleHandleW(L"user32.dll");
		const HMODULE winhttp = GetModuleHandleW(L"winhttp.dll");
		for (int i = 0; i < kApiCount; ++i)
		{
			HMODULE modules[2] = {};
			if (g_apis[i].dll == kSynthetic)
			{
				if (!g_real[i])
				{
					g_real[i] = i == aSignalObjectAndWaitSignal ? &g_signal_part : i == aPoolCallbackRuns ? &g_pool_part : &g_apc_part;
					publish_api(i);
				}
				continue; // nothing to patch
			}
			switch (g_apis[i].dll)
			{
			case kKernel: modules[0] = kernel32; modules[1] = kernelbase; break;
			case kWinsock: modules[0] = ws2; break;
			case kUser: modules[0] = user32; break;
			case kWinHttp: modules[0] = winhttp; break;
			}
			for (int n = 0; n < 2; ++n)
			{
				void* address = modules[n] ? reinterpret_cast<void*>(GetProcAddress(modules[n], g_apis[i].name)) : nullptr;
				if (!address)
					continue;
				if (!g_real[i])
				{
					g_real[i] = address; // kernel32's export first: the OS function the hooks call
					publish_api(i);
				}
				set_target(i, n, address);
			}
		}
	}

	// A DLL goes: its functions' addresses are no targets any more (another DLL can get them, and its functions got these
	// hooks), and loaded again, perhaps elsewhere, the hooks call it there. Only a DLL that can go: nothing the program
	// imports from it then.
	void forget_targets(const void* base, size_t size)
	{
		const auto in = [&](const void* address) { return address && size_t(static_cast<const BYTE*>(address) - static_cast<const BYTE*>(base)) < size; };
		AcquireSRWLockExclusive(&g_patch_lock);
		for (int i = 0; i < kApiCount; ++i)
		{
			if (g_apis[i].dll == kSynthetic)
				continue;
			for (int n = 0; n < 2; ++n)
				if (in(g_targets[i][n]))
					set_target(i, n, nullptr);
			if (in(g_real[i]))
				g_real[i] = nullptr;
		}
		ReleaseSRWLockExclusive(&g_patch_lock);
	}

	bool readable(const void* address)
	{
		MEMORY_BASIC_INFORMATION info;
		return VirtualQuery(address, &info, sizeof(info)) && info.State == MEM_COMMIT && !(info.Protect & (PAGE_NOACCESS | PAGE_GUARD));
	}

	// A module's import table; null: none, or not to be read. Every module of the program is asked, also other companies'
	// DLLs that hide or erase their header once they are loaded (copy protection): that crashed the program. Asked before
	// it is read, not only caught: the program's own crash handler would see the exception first.
	const IMAGE_IMPORT_DESCRIPTOR* imports(HMODULE m)
	{
		const auto base = reinterpret_cast<const BYTE*>(m);
		const auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(base);
		if (!readable(dos) || dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0)
			return nullptr;
		const auto nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(base + dos->e_lfanew);
		if (!readable(nt) || !readable(reinterpret_cast<const BYTE*>(nt + 1) - 1) || nt->Signature != IMAGE_NT_SIGNATURE ||
			nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC || nt->OptionalHeader.NumberOfRvaAndSizes <= IMAGE_DIRECTORY_ENTRY_IMPORT)
			return nullptr;
		const DWORD at = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT].VirtualAddress;
		if (!at || at >= nt->OptionalHeader.SizeOfImage || !readable(base + at))
			return nullptr;
		return reinterpret_cast<const IMAGE_IMPORT_DESCRIPTOR*>(base + at);
	}

	// Whether a module has the hooks: it imports them from this runtime.
	bool has_hooks(HMODULE m)
	{
		__try
		{
			if (auto imp = imports(m))
				for (; imp->Name; ++imp)
					if (_stricmp(reinterpret_cast<const char*>(m) + imp->Name, "ThreadInsightRuntime.dll") == 0)
						return true;
		}
		__except (EXCEPTION_EXECUTE_HANDLER) // a damaged table
		{
		}
		return false;
	}

	// The program's own modules (also a plugin with hooks in a folder of its own: its thread in Sleep was "busy") and the
	// C/C++ runtime; not the OS and other libraries, whose internal OS calls are not what the program does.
	bool should_patch(HMODULE m)
	{
		if (m == g_runtime)
			return false;
		if (m == GetModuleHandleW(nullptr) || has_hooks(m))
			return true;
		wchar_t path[MAX_PATH];
		const DWORD n = GetModuleFileNameW(m, path, MAX_PATH);
		if (!n || n >= MAX_PATH)
			return false;
		const wchar_t* name = wcsrchr(path, L'\\');
		name = name ? name + 1 : path;
		if (_wcsnicmp(path, g_exe_dir, wcslen(g_exe_dir)) == 0 && !wcschr(path + wcslen(g_exe_dir), L'\\'))
			return true;
		// The C and C++ runtimes, and the OpenMP runtimes (MSVC's /openmp: vcomp140; /openmp:llvm: libomp):
		// they start the program's worker threads and wait in them between parallel regions.
		static const wchar_t* const runtimes[] = { L"ucrtbase", L"msvcp", L"vcruntime", L"concrt", L"vcomp", L"libomp" };
		for (const wchar_t* runtime : runtimes)
			if (_wcsnicmp(name, runtime, wcslen(runtime)) == 0)
				return true;
		// Qt's DLLs (Qt6Core, Qt6Network, Qt5Core ...) wherever they are: its event loop, wait conditions and sockets
		// are there. Next to the exe (windeployqt) they were patched, from Qt's bin on PATH (Qt's Visual Studio tools,
		// a developer's PC) not: the threads were "running", no waits, links or sockets.
		static const wchar_t* const qt[] = { L"Qt6", L"Qt5" };
		for (const wchar_t* prefix : qt)
			if (_wcsnicmp(name, prefix, wcslen(prefix)) == 0)
				return true;
		return false;
	}

	// The hook for an address that is a target now, else null.
	void* hook_at(const void* address)
	{
		if (!address)
			return nullptr;
		// Asked for each import of each module when a DLL loads: one flat loop.
		void* const volatile* const targets = &g_targets[0][0];
		for (int n = 0; n < 2 * kApiCount; ++n)
			if (targets[n] == address)
				return g_apis[n / 2].hook;
		return nullptr;
	}

	void patch_module(HMODULE m)
	{
		__try
		{
			auto imp = imports(m);
			if (!imp)
				return;
			for (; imp->Name; ++imp)
				for (auto slot = reinterpret_cast<void**>(reinterpret_cast<BYTE*>(m) + imp->FirstThunk); *slot; ++slot)
					if (void* hook = hook_at(*slot))
					{
						DWORD old;
						if (VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &old))
						{
							std::atomic_ref<void*>(*slot).store(hook, std::memory_order_release);
							VirtualProtect(slot, sizeof(void*), old, &old);
						}
					}
		}
		__except (EXCEPTION_EXECUTE_HANDLER) // a damaged table
		{
		}
	}

	// Patches all eligible modules. Safe to repeat: entries already pointing to a hook no longer
	// match a target. Repeated for modules loaded later.
	void patch_all()
	{
		AcquireSRWLockExclusive(&g_patch_lock);
		collect_targets();
		HMODULE modules[1024];
		DWORD needed = 0;
		if (EnumProcessModules(GetCurrentProcess(), modules, sizeof(modules), &needed))
			for (DWORD i = 0; i < min(needed / sizeof(HMODULE), DWORD(1024)); ++i)
				if (should_patch(modules[i]))
					patch_module(modules[i]);
		ReleaseSRWLockExclusive(&g_patch_lock);
	}

	FARPROC hook_for(FARPROC address)
	{
		void* hook = hook_at(reinterpret_cast<void*>(address));
		return hook ? reinterpret_cast<FARPROC>(hook) : address;
	}

	using DllNotification = VOID(CALLBACK*)(ULONG reason, const void* data, PVOID context);
	using RegisterDllNotification = LONG(NTAPI*)(ULONG flags, DllNotification callback, PVOID context, PVOID* cookie);

	struct DllNotificationData // LDR_DLL_NOTIFICATION_DATA, the same for both reasons
	{
		ULONG flags;
		const void* full_name;
		const void* base_name;
		void* base;
		ULONG size;
	};

	VOID CALLBACK on_dll(ULONG reason, const void* data, PVOID)
	{
		if (reason == 1) // LDR_DLL_NOTIFICATION_REASON_LOADED
			patch_all();
		else if (reason == 2) // ..._UNLOADED
			if (auto dll = static_cast<const DllNotificationData*>(data))
				forget_targets(dll->base, dll->size);
	}

	void create_os_block()
	{
		wchar_t name[64];
		swprintf_s(name, L"Local\\ThreadInsight_%lu_os", GetCurrentProcessId());
		HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE,
			static_cast<DWORD>(lv::kOsBlockSize >> 32), static_cast<DWORD>(lv::kOsBlockSize), name);
		void* view = mapping ? MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, 0) : nullptr;
		if (!view)
			return;
		g_os = static_cast<lv::OsHeader*>(view);
		g_os->api_count = kApiCount;
		g_os->handle_table_size = lv::kHandleTableSize;
		g_handles = reinterpret_cast<lv::HandleInfo*>(reinterpret_cast<BYTE*>(view) + sizeof(lv::OsHeader) + lv::kMaxOsApis * sizeof(lv::OsApi));
		g_mute = reinterpret_cast<const uint64_t*>(g_handles + lv::kHandleTableSize);
		g_locks = reinterpret_cast<lv::LockOwner*>(const_cast<uint64_t*>(g_mute) + lv::kMuteTableSize);
		g_os->lock_table_size = lv::kLockTableSize;
		g_threads = reinterpret_cast<lv::ThreadStart*>(g_locks + lv::kLockTableSize);
		g_os->thread_table_size = lv::kThreadTableSize;
		g_read = reinterpret_cast<uint64_t*>(g_threads + lv::kThreadTableSize);
		g_os->read_table_size = lv::kReadTableSize;
		g_name_log = reinterpret_cast<lv::HandleInfo*>(g_read + lv::kReadTableSize);
		g_os->name_log_size = lv::kNameLogSize;
		g_os->mute_table_size = lv::kMuteTableSize;
		lv::os_hold_flag = &g_os->hold_when_full;
		lv_mute_table = g_mute;
		std::atomic_ref<uint32_t>(g_os->magic).store(lv::kOsMagic, std::memory_order_release);
	}
}

const volatile uint32_t* lv::os_hold_flag = nullptr;
// The mute table for the hooks' fast path (lv_hooks.asm): a muted function's call within the recording depth.
extern "C" const uint64_t* lv_mute_table = nullptr;

void lv::os_wait_for_reader(int slot, uint64_t written)
{
	if (!g_os || !g_read || slot < 0 || slot >= static_cast<int>(lv::kReadTableSize) ||
		!std::atomic_ref<uint32_t>(g_os->hold_when_full).load(std::memory_order_relaxed))
		return;
	// Read up to the event after the one this write overwrites: the reader never takes the event the writer may be
	// overwriting (events_written - ring size: it may be torn), so waiting for that one alone lost it at every full
	// ring (wideburst under the start hold: 1-2 events). One place stays free while held, also on
	// the first lap (the caller asks from written = ring size - 1 on).
	// kHoldWaitMs of the clock, not so many Sleep(1): a Sleep(1) lasts a timer tick (15.6 ms unless a program raised the
	// timer's resolution), and 100 of them held a thread 1.5 s instead of 0.1 s.
	const uint64_t needed = written + 2 - lv::kEventRingSize;
	if (std::atomic_ref<uint64_t>(g_read[slot]).load(std::memory_order_acquire) >= needed)
		return;
	const ULONGLONG start = GetTickCount64();
	while (std::atomic_ref<uint64_t>(g_read[slot]).load(std::memory_order_acquire) < needed)
	{
		if (!std::atomic_ref<uint32_t>(g_os->hold_when_full).load(std::memory_order_relaxed))
			return;
		if (GetTickCount64() - start >= lv::kHoldWaitMs)
		{
			std::atomic_ref<uint32_t>(g_os->hold_when_full).store(0, std::memory_order_relaxed); // the reader is gone
			return;
		}
		Sleep(1);
	}
}

void lv::os_wakes()
{
	// The owners of an earlier viewer's time: the locks released since were not written.
	if (g_locks)
		for (uint32_t i = 0; i < kLockTableSize; ++i)
		{
			const auto both = owner_and_seq(g_locks[i]);
			uint64_t now = both.load(std::memory_order_relaxed);
			while (static_cast<DWORD>(now) && !both.compare_exchange_weak(now, with_owner(0, static_cast<uint32_t>(now >> 32) + 2), std::memory_order_relaxed))
				;
		}
	// Handles named whose name has left the table: named again at their next call, this viewer may not have it.
	if (g_handles)
	{
		AcquireSRWLockExclusive(&g_handle_lock);
		for (auto& named : g_named)
			if (const uint64_t handle = named.load(std::memory_order_relaxed); handle && table_place(handle) < 0)
				named.store(0, std::memory_order_release);
		ReleaseSRWLockExclusive(&g_handle_lock);
	}
}

bool lv::os_muted(const void* fn)
{
	if (!g_mute)
		return false;
	const uint64_t f = reinterpret_cast<uint64_t>(fn);
	unsigned i = static_cast<unsigned>((f * 0x9E3779B97F4A7C15ull) >> (64 - lv::kMuteTableBits));
	for (unsigned probe = 0; probe < 16; ++probe, i = (i + 1) & (lv::kMuteTableSize - 1))
	{
		const uint64_t m = std::atomic_ref<const uint64_t>(g_mute[i]).load(std::memory_order_relaxed);
		if (m == f)
			return true;
		if (!m)
			return false;
	}
	return false;
}

namespace
{
	// Functions muted by the runtime since the reader's reset number (high half: OsHeader::mute_resets; low half: the
	// count), in one word: apart, a thread could zero the count after others had counted for the new number, or one
	// with an older number set it back.
	std::atomic<uint64_t> g_own_mutes{ 0 };

	// The count for the current reset number (an older number in the word: 0).
	uint32_t own_mutes(uint32_t resets)
	{
		const uint64_t word = g_own_mutes.load(std::memory_order_relaxed);
		return static_cast<uint32_t>(word >> 32) == resets ? static_cast<uint32_t>(word) : 0;
	}

	void count_own_mute(uint32_t resets)
	{
		uint64_t word = g_own_mutes.load(std::memory_order_relaxed);
		for (;;)
		{
			const uint32_t since = static_cast<uint32_t>(word >> 32);
			uint64_t next;
			if (since == resets)
				next = word + 1;
			else if (static_cast<int32_t>(resets - since) > 0)
				next = (uint64_t(resets) << 32) | 1; // a newer reset: counted anew
			else
				return; // this thread's number is older than the word's: not counted back
			if (g_own_mutes.compare_exchange_weak(word, next, std::memory_order_relaxed))
				return;
		}
	}
}

// By the runtime itself: at most a quarter of the table (the rest is the reader's; both take a free
// place with a compare-and-swap).
bool lv::os_mute(const void* fn)
{
	if (!g_mute || !g_os)
		return false;
	const uint32_t resets = std::atomic_ref<uint32_t>(g_os->mute_resets).load(std::memory_order_acquire);
	if (own_mutes(resets) >= lv::kMuteTableSize / 4)
		return false;
	uint64_t* table = const_cast<uint64_t*>(g_mute);
	const uint64_t f = reinterpret_cast<uint64_t>(fn);
	unsigned i = static_cast<unsigned>((f * 0x9E3779B97F4A7C15ull) >> (64 - lv::kMuteTableBits));
	for (unsigned probe = 0; probe < 16; ++probe, i = (i + 1) & (lv::kMuteTableSize - 1))
	{
		uint64_t m = std::atomic_ref<uint64_t>(table[i]).load(std::memory_order_relaxed);
		if (m == f)
			return true;
		if (!m)
		{
			if (std::atomic_ref<uint64_t>(table[i]).compare_exchange_strong(m, f, std::memory_order_relaxed))
			{
				count_own_mute(resets);
				return true;
			}
			if (m == f)
				return true;
		}
	}
	return false;
}

void lv::os_thread_ends()
{
	// APCs queued to this thread and not run: they never will be (an ending thread's APCs are dropped).
	const DWORD me = GetCurrentThreadId();
	AcquireSRWLockExclusive(&g_pending_lock);
	for (unsigned i = 0; g_pending_count && i < kPendingApcs; ++i)
		if (g_pending_apcs[i].token && g_pending_apcs[i].thread == me)
		{
			g_pending_apcs[i].token = 0;
			--g_pending_count;
		}
	ReleaseSRWLockExclusive(&g_pending_lock);
}

uint64_t lv::os_unread(int slot, uint64_t written)
{
	if (!g_os || !g_read || slot < 0 || slot >= static_cast<int>(lv::kReadTableSize))
		return 0;
	// While the start hold is on, a full ring waits for the reader (os_wait_for_reader) and loses nothing: no pressure
	// (muting there would only cut the start's record).
	if (std::atomic_ref<uint32_t>(g_os->hold_when_full).load(std::memory_order_relaxed))
		return 0;
	const uint32_t tick = std::atomic_ref<uint32_t>(g_os->reader_tick).load(std::memory_order_acquire);
	if (!tick || GetTickCount() - tick > lv::kReaderAliveMs)
		return 0;
	const uint64_t read = std::atomic_ref<uint64_t>(g_read[slot]).load(std::memory_order_relaxed);
	return written > read ? written - read : 0;
}

void lv::os_install(HINSTANCE runtime)
{
	g_runtime = runtime;
	const DWORD n = GetModuleFileNameW(nullptr, g_exe_dir, MAX_PATH);
	if (wchar_t* slash = n ? wcsrchr(g_exe_dir, L'\\') : nullptr)
		slash[1] = 0;
	create_os_block();
	patch_all();
	if (HMODULE ntdll = GetModuleHandleW(L"ntdll.dll"))
		if (auto reg = reinterpret_cast<RegisterDllNotification>(GetProcAddress(ntdll, "LdrRegisterDllNotification")))
		{
			PVOID cookie;
			reg(0, on_dll, nullptr, &cookie);
		}
}
