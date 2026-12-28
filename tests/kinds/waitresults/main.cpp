// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// waitresults: how waits end. Each waiting thread counts what its waits returned, and the program prints it at its end:
// what the viewer shows can be compared with it (a wait that timed out was woken by nobody, however many signals there were).
// - a semaphore released once at a time, three takers, most of their waits time out;
// - a dispatcher that waits for several objects at once: { stop, work, settings };
// - a condition variable, an address and a completion port waited on with a time limit;
// - a wait for all of two events;
// - a mutex whose owner ends without releasing it (abandoned).
//   waitresults [--runtime <seconds>]

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <thread>
#include <vector>

#pragma comment(lib, "synchronization.lib")

namespace waitresults
{
    using Stop = std::atomic<bool>;

    long long now()
    {
        LARGE_INTEGER t;
        QueryPerformanceCounter(&t); // 100 ns
        return t.QuadPart;
    }

    // What a thread's waits returned, and how many of those an object ended were waited for (it was not signalled already).
    struct Results
    {
        const char* name;
        long object[3] = {}, blocked[3] = {}, timeout = 0, abandoned = 0;
        explicit Results(const char* n) : name(n) {}
        void note(long long began, DWORD result)
        {
            if (result < WAIT_OBJECT_0 + 3)
            {
                ++object[result - WAIT_OBJECT_0];
                blocked[result - WAIT_OBJECT_0] += now() - began > 200;
            }
            else if (result == WAIT_TIMEOUT)
                ++timeout;
            else if (result == WAIT_ABANDONED)
                ++abandoned;
        }
        void print() const
        {
            std::printf("truth: %s objects %ld %ld %ld blocked %ld %ld %ld timeout %ld abandoned %ld\n", name, object[0], object[1], object[2],
                blocked[0], blocked[1], blocked[2], timeout, abandoned);
        }
    };

    class Giver
    {
    public:
        explicit Giver(HANDLE tokens) : m_tokens(tokens) {}
        void run(const Stop& stop)
        {
            while (!stop)
            {
                Sleep(30);
                ReleaseSemaphore(m_tokens, 1, nullptr);
            }
        }

    private:
        HANDLE m_tokens;
    };

    class Taker
    {
    public:
        Taker(HANDLE tokens, const char* name) : results(name), m_tokens(tokens) {}
        void run(const Stop& stop)
        {
            while (!stop)
            {
                const long long began = now();
                results.note(began, WaitForSingleObject(m_tokens, 20));
            }
        }
        Results results;

    private:
        HANDLE m_tokens;
    };

    // Waits for whatever comes first, the stop event first in its list, as such loops do.
    class Dispatcher
    {
    public:
        Dispatcher(HANDLE stop, HANDLE work, HANDLE settings) : m_handles{ stop, work, settings } {}
        void run()
        {
            for (;;)
            {
                const long long began = now();
                const DWORD result = WaitForMultipleObjects(3, m_handles, FALSE, INFINITE);
                results.note(began, result);
                if (result == WAIT_OBJECT_0)
                    return;
            }
        }
        Results results{ "Dispatcher" };

    private:
        HANDLE m_handles[3];
    };

    class Producer
    {
    public:
        explicit Producer(HANDLE work) : m_work(work) {}
        void run(const Stop& stop)
        {
            while (!stop)
            {
                Sleep(10);
                SetEvent(m_work);
            }
        }

    private:
        HANDLE m_work;
    };

    class Configurer
    {
    public:
        explicit Configurer(HANDLE settings) : m_settings(settings) {}
        void run(const Stop& stop)
        {
            while (!stop)
            {
                Sleep(47);
                SetEvent(m_settings);
            }
        }

    private:
        HANDLE m_settings;
    };

    struct Board
    {
        SRWLOCK lock = SRWLOCK_INIT;
        CONDITION_VARIABLE changed = CONDITION_VARIABLE_INIT;
        std::atomic<long> number{ 0 };
        HANDLE port = CreateIoCompletionPort(INVALID_HANDLE_VALUE, nullptr, 0, 0);
        HANDLE left = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        HANDLE right = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    };

    class ConditionWaiter
    {
    public:
        explicit ConditionWaiter(Board& board) : m_board(board) {}
        void run(const Stop& stop)
        {
            while (!stop)
            {
                AcquireSRWLockExclusive(&m_board.lock);
                const long long began = now();
                const BOOL woken = SleepConditionVariableSRW(&m_board.changed, &m_board.lock, 17, 0);
                results.note(began, woken ? WAIT_OBJECT_0 : GetLastError() == ERROR_TIMEOUT ? WAIT_TIMEOUT : WAIT_FAILED);
                ReleaseSRWLockExclusive(&m_board.lock);
            }
        }
        Results results{ "ConditionWaiter" };

    private:
        Board& m_board;
    };

    class AddressWaiter
    {
    public:
        explicit AddressWaiter(Board& board) : m_board(board) {}
        void run(const Stop& stop)
        {
            while (!stop)
            {
                long seen = m_board.number;
                const long long began = now();
                const BOOL woken = WaitOnAddress(&m_board.number, &seen, sizeof seen, 17);
                results.note(began, woken ? WAIT_OBJECT_0 : GetLastError() == ERROR_TIMEOUT ? WAIT_TIMEOUT : WAIT_FAILED);
            }
        }
        Results results{ "AddressWaiter" };

    private:
        Board& m_board;
    };

    class PortWaiter
    {
    public:
        explicit PortWaiter(Board& board) : m_board(board) {}
        void run(const Stop& stop)
        {
            while (!stop)
            {
                DWORD bytes;
                ULONG_PTR key;
                LPOVERLAPPED overlapped;
                const long long began = now();
                const BOOL got = GetQueuedCompletionStatus(m_board.port, &bytes, &key, &overlapped, 17);
                results.note(began, got ? WAIT_OBJECT_0 : GetLastError() == WAIT_TIMEOUT ? WAIT_TIMEOUT : WAIT_FAILED);
            }
        }
        Results results{ "PortWaiter" };

    private:
        Board& m_board;
    };

    class PairWaiter
    {
    public:
        explicit PairWaiter(Board& board) : m_board(board) {}
        void run(const Stop& stop)
        {
            const HANDLE both[] = { m_board.left, m_board.right };
            while (!stop)
            {
                const long long began = now();
                results.note(began, WaitForMultipleObjects(2, both, TRUE, 17) == WAIT_TIMEOUT ? WAIT_TIMEOUT : WAIT_OBJECT_0);
            }
        }
        Results results{ "PairWaiter" };

    private:
        Board& m_board;
    };

    // Wakes each of the board's waiters, one after the other.
    class Notifier
    {
    public:
        explicit Notifier(Board& board) : m_board(board) {}
        void run(const Stop& stop)
        {
            while (!stop)
            {
                Sleep(45);
                WakeConditionVariable(&m_board.changed);
                ++m_board.number;
                WakeByAddressSingle(&m_board.number);
                PostQueuedCompletionStatus(m_board.port, 1, 0, nullptr);
                SetEvent(m_board.left);
                Sleep(3);
                SetEvent(m_board.right);
            }
        }

    private:
        Board& m_board;
    };

    // Takes the mutex and ends with it: the next one that waits for it gets WAIT_ABANDONED.
    class Loser
    {
    public:
        explicit Loser(HANDLE mutex) : m_mutex(mutex) {}
        void run()
        {
            WaitForSingleObject(m_mutex, INFINITE);
            Sleep(30);
        }

    private:
        HANDLE m_mutex;
    };

    class Heir
    {
    public:
        explicit Heir(HANDLE mutex) : m_mutex(mutex) {}
        void run(const Stop& stop)
        {
            while (!stop)
            {
                std::thread loser([this] { Loser(m_mutex).run(); });
                Sleep(10); // it has the mutex
                results.note(0, WaitForSingleObject(m_mutex, INFINITE));
                ReleaseMutex(m_mutex);
                loser.join();
            }
        }
        Results results{ "Heir" };

    private:
        HANDLE m_mutex;
    };
}

int main(int argc, char** argv)
{
    using namespace waitresults;
    int seconds = 3600;
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--runtime")
            seconds = std::atoi(argv[++i]);
    std::printf("waitresults: %d s\n", seconds);

    Stop stop{ false };
    HANDLE tokens = CreateSemaphoreW(nullptr, 0, 1000, nullptr), ended = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    HANDLE work = CreateEventW(nullptr, FALSE, FALSE, nullptr), settings = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    Board board;
    Giver giver(tokens);
    Taker takers[] = { Taker(tokens, "Taker1"), Taker(tokens, "Taker2"), Taker(tokens, "Taker3") };
    Dispatcher dispatcher(ended, work, settings);
    Producer producer(work);
    Configurer configurer(settings);
    ConditionWaiter condition(board);
    AddressWaiter address(board);
    PortWaiter port(board);
    PairWaiter pair(board);
    Notifier notifier(board);
    Heir heir(CreateMutexW(nullptr, FALSE, nullptr));

    std::vector<std::thread> threads;
    for (Taker& taker : takers)
        threads.emplace_back([&] { taker.run(stop); });
    threads.emplace_back([&] { dispatcher.run(); });
    threads.emplace_back([&] { condition.run(stop); });
    threads.emplace_back([&] { address.run(stop); });
    threads.emplace_back([&] { port.run(stop); });
    threads.emplace_back([&] { pair.run(stop); });
    threads.emplace_back([&] { heir.run(stop); });
    threads.emplace_back([&] { giver.run(stop); });
    threads.emplace_back([&] { producer.run(stop); });
    threads.emplace_back([&] { configurer.run(stop); });
    threads.emplace_back([&] { notifier.run(stop); });
    Sleep(DWORD(seconds) * 1000);
    stop = true;
    SetEvent(ended);
    for (std::thread& t : threads)
        t.join();

    for (const Taker& taker : takers)
        taker.results.print();
    for (const Results* r : { &dispatcher.results, &condition.results, &address.results, &port.results, &pair.results, &heir.results })
        r->print();
    return 0;
}
