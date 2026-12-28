// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// harmless: calls that ThreadInsight's hooks once changed (the program ended or stood still, also without
// a viewer). Each does what it does without ThreadInsight, else the exit code is not 0:
// - sockets with a path (AF_UNIX) of any length, an address shorter than its family's at the end of a page, and one that
//   is not there at all (Windows returns an error for both);
// - WSAPoll and MsgWaitForMultipleObjects with a count and no list (an error too; the hooks read the list);
// - a lock used while a thread that uses other locks is suspended, all of them with the same first place in ThreadInsight's
//   lock table. Each round suspends it in the middle of writing that place (tried until it is). The other thread's lock goes
//   to another place then, and the interrupted write is done as begun. Once all locks are free the table names no owner for
//   any. Locks held at the same time keep their owners, also when others with the same first place come and go.
// - GetProcAddress while DLLs with hooked functions load and go: always the function asked for (now and
//   then another hooked one), and winhttp.dll's when it is loaded again at another address (it ended the program).
// The sockets' files are made in a folder of its own.
// Run by tests/start-checks. Without the hooks built in it fails (it would pass and prove nothing), but for --plain:
// what the calls do without ThreadInsight. --locks: only the locks; --dlls: only the DLLs.

#include <winsock2.h>
#include <afunix.h>
#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <initializer_list>
#include <thread>
#include <vector>

#include "../../../src/ThreadInsight.Runtime/lv_shared.h"

#pragma comment(lib, "ws2_32")
#pragma comment(lib, "user32")

namespace
{
    int g_failed = 0;

    void expect(bool ok, const char* what, int value)
    {
        if (!ok)
        {
            ++g_failed;
            std::printf("FAILED: %s (%d), error %lu\n", what, value, GetLastError());
            std::fflush(stdout);
        }
    }

    sockaddr_un unixAddress(int length)
    {
        sockaddr_un a = {};
        a.sun_family = AF_UNIX;
        std::memset(a.sun_path, 'x', length);
        std::memcpy(a.sun_path, "lv", 2);
        return a;
    }

    // The sockets' files: in a new folder (their names are short, and a file of the user's could have one of them).
    wchar_t g_folder[MAX_PATH], g_before[MAX_PATH];

    void enterFolder()
    {
        wchar_t temp[MAX_PATH];
        GetTempPathW(MAX_PATH, temp);
        GetCurrentDirectoryW(MAX_PATH, g_before);
        swprintf_s(g_folder, L"%slv_harmless_%lu_%llu", temp, GetCurrentProcessId(), GetTickCount64());
        if (!CreateDirectoryW(g_folder, nullptr) || !SetCurrentDirectoryW(g_folder))
        {
            expect(false, "a folder for the sockets", 0);
            std::exit(g_failed);
        }
    }

    void leaveFolder()
    {
        if (!g_folder[0])
            return;
        SetCurrentDirectoryW(g_before);
        expect(RemoveDirectoryW(g_folder) != 0, "the sockets' folder empty and removed", 0);
    }

    void listenOn(int length)
    {
        const sockaddr_un a = unixAddress(length);
        SOCKET listener = socket(AF_UNIX, SOCK_STREAM, 0), client = socket(AF_UNIX, SOCK_STREAM, 0);
        expect(bind(listener, reinterpret_cast<const sockaddr*>(&a), sizeof(a)) == 0, "bind to a path", length);
        expect(listen(listener, 4) == 0, "listen on a path", length);
        expect(connect(client, reinterpret_cast<const sockaddr*>(&a), sizeof(a)) == 0, "connect to a path", length);
        SOCKET accepted = accept(listener, nullptr, nullptr);
        expect(accepted != INVALID_SOCKET, "accept on a path", length);
        closesocket(accepted);
        closesocket(client);
        closesocket(listener);
        DeleteFileA(a.sun_path);
    }

    void connectBad()
    {
        char* page = static_cast<char*>(VirtualAlloc(nullptr, 8192, MEM_RESERVE, PAGE_NOACCESS));
        VirtualAlloc(page, 4096, MEM_COMMIT, PAGE_READWRITE);
        const sockaddr_un a = unixAddress(20); // nobody listens there
        for (int length : { 1, 2, 8, 23 })
        {
            char* at = page + 4096 - length; // nothing to read after it
            std::memcpy(at, &a, length);
            SOCKET s = socket(AF_UNIX, SOCK_STREAM, 0);
            expect(connect(s, reinterpret_cast<sockaddr*>(at), length) != 0, "connect with a short address", length);
            closesocket(s);
        }
        SOCKET s = socket(AF_INET, SOCK_STREAM, 0);
        const int result = connect(s, reinterpret_cast<sockaddr*>(0x10), sizeof(sockaddr_in));
        expect(result != 0 && WSAGetLastError() == WSAEFAULT, "connect without an address", result);
        closesocket(s);
        SOCKET u = socket(AF_INET, SOCK_DGRAM, 0);
        const int sent = sendto(u, "x", 1, 0, reinterpret_cast<sockaddr*>(0x10), sizeof(sockaddr_in));
        expect(sent < 0 && WSAGetLastError() == WSAEFAULT, "sendto without an address", sent);
        closesocket(u);
    }

    // (WaitForMultipleObjects reads the list itself: it ends the program also without the hooks.)
    void waitForNoList()
    {
        const int ready = WSAPoll(nullptr, 1, 0);
        expect(ready == SOCKET_ERROR && WSAGetLastError() == WSAEFAULT, "WSAPoll without a list", ready);
        const DWORD ended = MsgWaitForMultipleObjects(1, nullptr, FALSE, 0, QS_ALLINPUT);
        expect(ended == WAIT_FAILED, "MsgWaitForMultipleObjects without a list", int(ended));
    }

    // The runtime's own hash (lv_os.cpp, lock_home).
    unsigned entryOf(const void* lock)
    {
        return static_cast<unsigned>((reinterpret_cast<uint64_t>(lock) * 0x9E3779B97F4A7C15ull) >> 52) & (lv::kLockTableSize - 1);
    }

    // Two locks in turn: each time the entry is the other's, so it is written in more than one step. Told to stop, the
    // thread stands after the call it is in: what that call wrote is the entry's content then.
    struct Writer
    {
        SRWLOCK* lock[2];
        std::atomic<bool> stop{ false };
        HANDLE stands = CreateEventW(nullptr, TRUE, FALSE, nullptr), end = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    };

    DWORD WINAPI useTwo(void* writer)
    {
        Writer& w = *static_cast<Writer*>(writer);
        for (int i = 0;; i ^= 1)
        {
            AcquireSRWLockExclusive(w.lock[i]);
            const bool stop = w.stop;
            if (stop)
            {
                SetEvent(w.stands);
                WaitForSingleObject(w.end, INFINITE);
            }
            ReleaseSRWLockExclusive(w.lock[i]);
            if (stop)
                return 0;
        }
    }

    uint32_t seqOf(const lv::LockOwner* entry) { return *static_cast<const volatile uint32_t*>(&entry->seq); }

    DWORD WINAPI useOther(void* lock)
    {
        for (int i = 0; i < 1000; ++i)
        {
            AcquireSRWLockExclusive(static_cast<SRWLOCK*>(lock));
            ReleaseSRWLockExclusive(static_cast<SRWLOCK*>(lock));
        }
        return 0;
    }

    // The owner the table has for a lock, 0: none; ~0u: it is there twice.
    uint32_t ownerOf(const lv::LockOwner* table, const void* lock)
    {
        uint32_t owner = 0;
        for (uint32_t i = 0; i < lv::kLockTableSize; ++i)
            if (table[i].lock == reinterpret_cast<uint64_t>(lock) && table[i].owner)
                owner = owner ? ~0u : table[i].owner;
        return owner;
    }

    // Locks with one first place, all held at once, one more than there are places: all but one have their owner in the table
    // (the last one took the first's). With one less, others that come and go change nothing.
    void heldLocks(const lv::LockOwner* table, SRWLOCK* const* locks, int count)
    {
        const uint32_t me = GetCurrentThreadId();
        const int places = int(lv::kLockPlaces);
        int wrong = 0;
        for (int i = 0; i < places - 1; ++i)
            AcquireSRWLockExclusive(locks[i]);
        for (int i = places; i < count; ++i)
        {
            AcquireSRWLockExclusive(locks[i]);
            wrong += ownerOf(table, locks[i]) != me;
            ReleaseSRWLockExclusive(locks[i]);
            wrong += ownerOf(table, locks[i]) != 0;
        }
        for (int i = 0; i < places - 1; ++i)
            wrong += ownerOf(table, locks[i]) != me;
        expect(wrong == 0, "locks held lost their owner to others", wrong);
        AcquireSRWLockExclusive(locks[places - 1]);
        AcquireSRWLockExclusive(locks[places]);
        expect(ownerOf(table, locks[places]) == me, "more locks held than places: the last one has its owner", 0);
        wrong = 0;
        for (int i = 0; i <= places; ++i)
        {
            ReleaseSRWLockExclusive(locks[i]);
            wrong += ownerOf(table, locks[i]) != 0;
        }
        expect(wrong == 0, "locks released have an owner", wrong);
    }

    void lockTable(int rounds, bool plain)
    {
        const size_t count = (16 << 20) / sizeof(SRWLOCK);
        SRWLOCK* locks = static_cast<SRWLOCK*>(VirtualAlloc(nullptr, count * sizeof(SRWLOCK), MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
        SRWLOCK* sharing[20] = {}; // the suspended thread's two, the other thread's; all: heldLocks
        size_t found = 0;
        for (size_t i = 0; i < count && found < std::size(sharing); ++i)
            if (entryOf(&locks[i]) == entryOf(&locks[0]))
                sharing[found++] = &locks[i];
        wchar_t name[64];
        swprintf_s(name, L"Local\\ThreadInsight_%lu_os", GetCurrentProcessId());
        HANDLE mapping = OpenFileMappingW(FILE_MAP_READ, FALSE, name); // none: built without ThreadInsight
        const char* os = mapping ? static_cast<const char*>(MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, 0)) : nullptr;
        const lv::LockOwner* table = os ? reinterpret_cast<const lv::LockOwner*>(os + sizeof(lv::OsHeader) + lv::kMaxOsApis * sizeof(lv::OsApi) +
            lv::kHandleTableSize * sizeof(lv::HandleInfo) + lv::kMuteTableSize * sizeof(uint64_t)) : nullptr;
        const lv::LockOwner* entry = table ? table + entryOf(&locks[0]) : nullptr;
        expect(plain || entry, "Thread::Insight's lock table found", 0); // else this checks nothing
        // The table is written only while a viewer is there: this test is one. The hooks look every 200 ms.
        swprintf_s(name, L"Local\\ThreadInsight_%lu_viewer", GetCurrentProcessId());
        HANDLE viewer = CreateEventW(nullptr, TRUE, FALSE, name);
        Sleep(700);
        if (entry)
        {
            // Taken with a viewer, released without one: the next viewer must not be told the old owner.
            AcquireSRWLockExclusive(&locks[0]);
            expect(entry->owner == GetCurrentThreadId(), "a lock's owner is in the table while a viewer is there", entry->owner);
            CloseHandle(viewer);
            Sleep(700);
            ReleaseSRWLockExclusive(&locks[0]);
            viewer = CreateEventW(nullptr, TRUE, FALSE, name);
            Sleep(700);
            expect(entry->owner == 0, "a lock released while no viewer was there keeps no owner", entry->owner);
            heldLocks(table, sharing, int(std::size(sharing)));
        }
        int stood = 0, touched = 0, lost = 0, owned = 0, missed = 0;
        for (int i = 0; i < rounds; ++i)
        {
            Writer writer = { { sharing[0], sharing[1] } };
            HANDLE one = CreateThread(nullptr, 0, useTwo, &writer, 0, nullptr);
            Sleep(1);
            uint32_t before = 0;
            bool caught = false; // it stands in the middle of a write (without the table: anywhere)
            for (int tries = 0; tries < 100000 && !caught; ++tries)
            {
                SuspendThread(one);
                CONTEXT context = {};
                context.ContextFlags = CONTEXT_CONTROL;
                GetThreadContext(one, &context); // it stands now
                before = entry ? seqOf(entry) : 0;
                caught = !entry || (before & 1) != 0;
                if (!caught)
                {
                    ResumeThread(one);
                    for (int spin = 0; spin < 50 + tries % 97; ++spin)
                        YieldProcessor();
                }
            }
            if (!caught)
                ++missed;
            else
            {
                HANDLE two = CreateThread(nullptr, 0, useOther, sharing[2], 0, nullptr);
                const bool still = WaitForSingleObject(two, 1000) == WAIT_TIMEOUT;
                stood += still;
                touched += entry && seqOf(entry) != before; // the place being written is the one writing's alone
                writer.stop = true;
                ResumeThread(one);
                WaitForSingleObject(writer.stands, INFINITE); // after the interrupted write, holding the lock
                WaitForSingleObject(two, INFINITE);
                if (table) // it holds one of its two locks
                    lost += ownerOf(table, sharing[0]) + ownerOf(table, sharing[1]) != GetThreadId(one);
                CloseHandle(two);
            }
            writer.stop = true;
            SetEvent(writer.end);
            WaitForSingleObject(one, INFINITE);
            CloseHandle(one);
            CloseHandle(writer.stands);
            CloseHandle(writer.end);
            if (table)
                for (const SRWLOCK* lock : { sharing[0], sharing[1], sharing[2] })
                    owned += ownerOf(table, lock) != 0;
            if (entry)
                owned += (seqOf(entry) & 1) != 0;
        }
        CloseHandle(viewer);
        expect(missed == 0, "never suspended in the middle of a write, rounds", missed); // nothing checked then
        expect(stood == 0, "a lock stood still while another's thread was suspended, rounds", stood);
        expect(touched == 0, "a place written by two threads at once, rounds", touched);
        expect(lost == 0, "an interrupted write not done, rounds", lost);
        expect(owned == 0, "an owner named for a free lock, rounds", owned);
    }
}

namespace
{
    // Some threads look functions up while winhttp.dll loads and goes, and version.dll loads while it is gone.
    void lookUpFunctions(int rounds, bool plain)
    {
        static const char* const names[] = { "SetEvent", "ReleaseMutex", "SetWaitableTimer", "SignalObjectAndWait", "QueueUserAPC" };
        constexpr int count = int(std::size(names));
        const HMODULE kernel = GetModuleHandleW(L"kernel32.dll");
        FARPROC right[count];
        for (int i = 0; i < count; ++i)
            right[i] = GetProcAddress(kernel, names[i]);
        std::atomic<bool> stop{ false };
        std::atomic<int> wrong{ 0 };
        std::vector<std::thread> lookers;
        for (int t = 0; t < 4; ++t)
            lookers.emplace_back([&] {
                while (!stop)
                    for (int i = 0; i < count; ++i)
                        if (GetProcAddress(kernel, names[i]) != right[i])
                            ++wrong;
            });
        for (int n = 0; n < rounds; ++n)
        {
            const HMODULE http = LoadLibraryW(L"winhttp.dll");
            if (http)
                FreeLibrary(http);
            if (const HMODULE version = LoadLibraryW(L"version.dll"))
                FreeLibrary(version);
        }
        stop = true;
        for (std::thread& looker : lookers)
            looker.join();
        expect(wrong == 0, "GetProcAddress gave another function", wrong);

        // Loaded again with its old place taken. Read without a request: an error each time, from the function itself.
        using ReadData = BOOL(WINAPI*)(void*, void*, DWORD, DWORD*);
        void* before = nullptr;
        for (int n = 0; n < 2; ++n)
        {
            const HMODULE http = LoadLibraryW(L"winhttp.dll");
            expect(http && http != before, "winhttp.dll at another address", n);
            const auto read = http ? reinterpret_cast<ReadData>(GetProcAddress(http, "WinHttpReadData")) : nullptr;
            HMODULE owner = nullptr;
            GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, reinterpret_cast<LPCWSTR>(read), &owner);
            expect((owner == http) == plain, "WinHttpReadData hooked", n);
            char byte;
            DWORD got = 0;
            expect(read && !read(nullptr, &byte, 1, &got), "WinHttpReadData without a request", n);
            if (http)
                FreeLibrary(http);
            expect(!GetModuleHandleW(L"winhttp.dll"), "winhttp.dll is gone", n);
            before = http;
            if (n == 0)
                expect(VirtualAlloc(http, 4096, MEM_RESERVE, PAGE_NOACCESS) != nullptr, "its place taken", n);
        }
    }
}

int main(int argc, char** argv)
{
    const bool plain = argc > 1 && std::strcmp(argv[1], "--plain") == 0;
    expect((GetModuleHandleW(L"ThreadInsightRuntime.dll") == nullptr) == plain, plain ? "built with the hooks" : "built without the hooks", 0);
    WSADATA data;
    WSAStartup(MAKEWORD(2, 2), &data);
    const bool onlyDlls = argc > 1 && std::strcmp(argv[1], "--dlls") == 0, onlyLocks = argc > 1 && std::strcmp(argv[1], "--locks") == 0;
    if (!onlyLocks)
        lookUpFunctions(400, plain);
    if (!onlyLocks && !onlyDlls)
    {
        enterFolder();
        for (int length : { 5, 74, 75, 94, 95, 107 })
            listenOn(length);
        connectBad();
        waitForNoList();
    }
    if (!onlyDlls)
        lockTable(40, plain);
    leaveFolder();
    std::printf("%s\n", g_failed ? "harmless: FAILED" : "harmless: ok");
    std::fflush(stdout);
    return g_failed;
}
