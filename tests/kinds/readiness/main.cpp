// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// readiness: which of its objects ended a wait, as the runtime records it (tests/start-checks compares its events with
// what this program prints). select and WSAPoll with sockets ready to read, to write, with urgent data; waits for all of
// several objects. Each case has a first socket (or object) of its own, by which its events are found.
//
//   case <api> <first> <the one that ended it, 0: not one another thread's signal can have made ready>
//   all <api> <All or TimedOut: how it ends> <first> <the others it names, in order>
//
// --last-error: waits, and a function of its own, that leave the program's last error alone, after a line of input (tests/start-checks runs it with
// a runtime that gets no memory for its events). Says how many came back with another one.
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <utility>
#include <vector>

namespace readiness
{
    using Handle = unsigned long long;

    class Sockets
    {
    public:
        Sockets()
        {
            WSADATA data;
            WSAStartup(MAKEWORD(2, 2), &data);
            m_listener = socket(AF_INET, SOCK_STREAM, 0);
            sockaddr_in any{};
            any.sin_family = AF_INET;
            any.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
            int size = sizeof any;
            if (bind(m_listener, reinterpret_cast<sockaddr*>(&any), size) || listen(m_listener, 64) ||
                getsockname(m_listener, reinterpret_cast<sockaddr*>(&m_address), &size))
                std::exit(3);
        }

        // Two connected sockets: the first one has nothing to read until the second one sends.
        std::pair<SOCKET, SOCKET> connected()
        {
            const SOCKET a = socket(AF_INET, SOCK_STREAM, 0);
            if (connect(a, reinterpret_cast<sockaddr*>(&m_address), sizeof m_address))
                std::exit(4);
            return { a, accept(m_listener, nullptr, nullptr) };
        }
        SOCKET idle() { return connected().first; }
        SOCKET readable()
        {
            const auto [a, b] = connected();
            send(b, "x", 1, 0);
            waitFor(a, false);
            return a;
        }
        SOCKET urgent() // in the exception set
        {
            const auto [a, b] = connected();
            send(b, "!", 1, MSG_OOB);
            waitFor(a, true);
            return a;
        }

    private:
        static void waitFor(SOCKET s, bool urgent)
        {
            fd_set set;
            FD_ZERO(&set);
            FD_SET(s, &set);
            const timeval limit{ 5, 0 };
            if (select(0, urgent ? nullptr : &set, nullptr, urgent ? &set : nullptr, &limit) != 1)
                std::exit(5);
        }

        SOCKET m_listener;
        sockaddr_in m_address{};
    };

    struct SelectCase
    {
        std::vector<SOCKET> read, write, except;
        Handle ended;
        int ready;
        Handle first() const { return read[0]; }

        bool run() const
        {
            fd_set sets[3];
            const std::vector<SOCKET>* from[] = { &read, &write, &except };
            for (int i = 0; i < 3; ++i)
            {
                FD_ZERO(&sets[i]);
                for (SOCKET s : *from[i])
                    FD_SET(s, &sets[i]);
            }
            const timeval limit{ 0, 2000 };
            return select(0, &sets[0], &sets[1], &sets[2], &limit) == ready;
        }
    };

    struct PollCase
    {
        std::vector<WSAPOLLFD> sockets;
        Handle ended;
        int ready;
        Handle first() const { return sockets[0].fd; }
        bool run()
        {
            return WSAPoll(sockets.data(), ULONG(sockets.size()), 2) == ready;
        }
    };

    struct AllCase
    {
        static constexpr DWORD kError = 5432;
        const char* api;
        std::vector<HANDLE> objects;
        bool signalled;
        DWORD ms = 2;
        // (Nor does the hook change the program's last error: these waits leave it alone.)
        bool run() const
        {
            const DWORD n = DWORD(objects.size()), expected = signalled ? WAIT_OBJECT_0 : WAIT_TIMEOUT;
            SetLastError(kError);
            const DWORD result = api[0] == 'M' ? MsgWaitForMultipleObjectsEx(n, objects.data(), ms, 0, MWMO_WAITALL)
                : WaitForMultipleObjects(n, objects.data(), TRUE, ms);
            const DWORD error = GetLastError();
            SetLastError(kError);
            const bool any = !signalled || WaitForMultipleObjects(n, objects.data(), FALSE, 2) == WAIT_OBJECT_0;
            return result == expected && error == kError && any && GetLastError() == kError;
        }
    };
}

namespace readiness
{
    __declspec(noinline) void ownFunction() {}

    class LastErrors
    {
    public:
        LastErrors()
        {
            for (DWORD i = 0; i < kCount; ++i)
            {
                m_set[i] = CreateEventW(nullptr, TRUE, TRUE, nullptr);
                m_notSet[i] = CreateEventW(nullptr, TRUE, i != kCount - 1, nullptr); // the last one never
            }
        }

        // Each error set and looked at right around its call: no other hooked function between them.
        void tryAll()
        {
            SetLastError(kError);
            m_one += WaitForSingleObject(m_set[0], 1000) != WAIT_OBJECT_0 || GetLastError() != kError;
            SetLastError(kError);
            m_any += WaitForMultipleObjects(kCount, m_set, FALSE, 1000) != WAIT_OBJECT_0 || GetLastError() != kError;
            SetLastError(kError);
            m_all += WaitForMultipleObjects(kCount, m_set, TRUE, 1000) != WAIT_OBJECT_0 || GetLastError() != kError;
            SetLastError(kError);
            m_allNow += WaitForMultipleObjects(kCount, m_set, TRUE, 0) != WAIT_OBJECT_0 || GetLastError() != kError;
            SetLastError(kError);
            m_polled += WaitForMultipleObjects(kCount, m_notSet, TRUE, 0) != WAIT_TIMEOUT || GetLastError() != kError;
            SetLastError(kError);
            m_signal += !SetEvent(m_set[0]) || GetLastError() != kError;
            SetLastError(kError);
            ownFunction();
            m_own += GetLastError() != kError;
            // A call that fails says why, also then.
            SetLastError(kError);
            m_failed += WaitForSingleObject(nullptr, 0) != WAIT_FAILED || GetLastError() != ERROR_INVALID_HANDLE;
        }

        void say() const
        {
            std::printf("another last error, of 1000 each: one %d, any %d, all %d, all without waiting %d, all polled %d, SetEvent %d, own function %d, failed %d\n",
                m_one, m_any, m_all, m_allNow, m_polled, m_signal, m_own, m_failed);
        }

    private:
        static constexpr DWORD kError = 5432, kCount = MAXIMUM_WAIT_OBJECTS;
        HANDLE m_set[kCount], m_notSet[kCount];
        int m_one = 0, m_any = 0, m_all = 0, m_allNow = 0, m_polled = 0, m_signal = 0, m_own = 0, m_failed = 0;
    };
}

namespace readiness
{
    // --waits: a thread for each of these calls, again and again in one function of its own (waits). After a line of input
    // nothing else runs in it: the call is the first hook that runs after a viewer asked for the threads' stacks again.
    volatile bool onlyWaits = false; // (not std::atomic: its functions have hooks too)
    const HANDLE never[2] = { CreateEventW(nullptr, TRUE, FALSE, nullptr), CreateEventW(nullptr, TRUE, FALSE, nullptr) };

    DWORD WINAPI waits(void* which)
    {
        SRWLOCK lock = SRWLOCK_INIT;
        CONDITION_VARIABLE condition = CONDITION_VARIABLE_INIT;
        AcquireSRWLockExclusive(&lock);
        const HANDLE port = CreateIoCompletionPort(INVALID_HANDLE_VALUE, nullptr, 0, 1);
        for (;;)
        {
            if (!onlyWaits)
                ownFunction(); // a thread is known from its first function on
            switch (reinterpret_cast<size_t>(which))
            {
            case 0: Sleep(1); break;
            case 1: SleepEx(1, TRUE); break;
            case 2: WaitForSingleObject(never[0], 1); break;
            case 3: WaitForSingleObjectEx(never[0], 1, TRUE); break;
            case 4: WaitForMultipleObjects(2, never, FALSE, 1); break;
            case 5: WaitForMultipleObjects(2, never, TRUE, 1); break;
            case 6: MsgWaitForMultipleObjectsEx(2, never, 1, 0, 0); break;
            case 7: SleepConditionVariableSRW(&condition, &lock, 1, 0); break;
            case 8: { DWORD n; ULONG_PTR key; OVERLAPPED* o; GetQueuedCompletionStatus(port, &n, &key, &o, 1); break; }
            }
        }
    }
    constexpr size_t kWaits = 9;

    // And one that, after the line, makes no OS call it has a hook for until the next line, then starts a thread: that
    // CreateThread is its first hook since the viewer came (where it was started from).
    volatile bool startOne = false;
    DWORD WINAPI child(void*) { return 0; }
    DWORD WINAPI starts(void*)
    {
        while (!onlyWaits)
        {
            ownFunction();
            Sleep(1);
        }
        while (!startOne)
            SwitchToThread(); // (no hook)
        CloseHandle(CreateThread(nullptr, 0, child, nullptr, 0, nullptr));
        return 0;
    }
}

int main(int argc, char** argv)
{
    using namespace readiness;
    if (argc > 1 && std::string_view(argv[1]) == "--waits")
    {
        for (size_t i = 0; i < kWaits; ++i)
            CloseHandle(CreateThread(nullptr, 0, waits, reinterpret_cast<void*>(i), 0, nullptr));
        CloseHandle(CreateThread(nullptr, 0, starts, nullptr, 0, nullptr));
        std::printf("ready %lu\n", GetCurrentThreadId()); // the thread of main
        std::fflush(stdout);
        std::getchar();
        onlyWaits = true;
        std::printf("only waits\n");
        std::fflush(stdout);
        std::getchar();
        startOne = true;
        std::printf("starts one\n");
        std::fflush(stdout);
        std::getchar(); // then main returns
        return 0;
    }
    if (argc > 1 && std::string_view(argv[1]) == "--last-error")
    {
        LastErrors errors;
        std::printf("ready\n");
        std::fflush(stdout);
        std::getchar();
        for (int i = 0; i < 1000; ++i)
            errors.tryAll();
        errors.say();
        return 0;
    }
    int seconds = 3600;
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--runtime")
            seconds = std::atoi(argv[++i]);

    Sockets sockets;
    std::vector<SelectCase> selects;
    const SOCKET toRead = sockets.readable(), alsoToRead = sockets.readable(), urgent = sockets.urgent(), toWrite = sockets.idle();
    selects.push_back({ { sockets.idle(), toRead }, {}, {}, toRead, 1 });
    selects.push_back({ { sockets.idle() }, { toWrite }, {}, 0, 1 });
    selects.push_back({ { sockets.idle() }, {}, { urgent }, 0, 1 });
    selects.push_back({ { sockets.idle(), toRead }, { toWrite }, { urgent }, toRead, 3 });
    selects.push_back({ { sockets.idle(), toRead, alsoToRead }, {}, {}, toRead, 2 });
    const auto read = [](SOCKET s) { return WSAPOLLFD{ s, POLLRDNORM, 0 }; };
    const auto write = [](SOCKET s) { return WSAPOLLFD{ s, POLLWRNORM, 0 }; };
    std::vector<PollCase> polls;
    polls.push_back({ { read(sockets.idle()), read(toRead) }, toRead, 1 });
    polls.push_back({ { read(sockets.idle()), write(toWrite) }, 0, 1 });
    polls.push_back({ { read(sockets.idle()), write(toWrite), read(toRead) }, toRead, 2 });

    const auto event = [](bool set) { return CreateEventW(nullptr, TRUE, set, nullptr); };
    std::vector<AllCase> all;
    all.push_back({ "WaitForMultipleObjects", { event(true), event(true), event(true) }, true });
    all.push_back({ "WaitForMultipleObjects", { event(true), event(true), event(false) }, false }); // times out
    all.push_back({ "MsgWaitForMultipleObjectsEx", { event(true), event(true), event(false) }, false });
    all.push_back({ "WaitForMultipleObjects", { event(true), event(true), event(true) }, true, 0 });
    all.push_back({ "WaitForMultipleObjects", { event(true), event(true), event(false) }, false, 0 }); // names only the first

    for (const SelectCase& c : selects)
        std::printf("case select %llu %llu\n", c.first(), c.ended);
    for (const PollCase& c : polls)
        std::printf("case WSAPoll %llu %llu\n", c.first(), c.ended);
    for (const AllCase& c : all)
    {
        std::printf("all %s %s", c.api, c.signalled ? "All" : "TimedOut");
        for (HANDLE h : c.objects)
            if (h == c.objects[0] || c.signalled || c.ms)
                std::printf(" %llu", Handle(h));
        std::printf("\n");
    }
    std::printf("ready\n");
    std::fflush(stdout);

    for (const ULONGLONG end = GetTickCount64() + ULONGLONG(seconds) * 1000; GetTickCount64() < end; Sleep(10))
    {
        bool right = true;
        for (const SelectCase& c : selects)
            right &= c.run();
        for (PollCase& c : polls)
            right &= c.run();
        for (const AllCase& c : all)
            right &= c.run();
        if (!right)
        {
            std::printf("wrong: a call returned something else than this program expects\n");
            return 1;
        }
    }
    return 0;
}
