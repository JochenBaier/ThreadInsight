// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// deadlocks: threads that wait for each other, and some that only look like it. After 3 s of normal work, by --what:
//   ring     12 philosophers take their left fork, then their right one, all at once: a deadlock of 12 threads. A guest
//            waits for a fork too: blocked by the deadlock, not in it.
//   handoff  a lock that was handed on: First has A, Second and Third wait for it; Second gets it, then needs B, which Third
//            has. That First is not A's owner any more, only the lock itself tells.
//   pool     a client waits for an answer that one of two workers computes (it takes forever), the other one is idle:
//            no deadlock.
//   pairs    an asker and an answerer, --rounds times without a pause (or --pause <us>), then the answer is forgotten: both
//            wait for each other after very many signals on the same two events.
//   mutexes  the ring with Win32 mutexes (5 diners; some mutexes named, one opened by its name), and a guest: their
//            owners are told only by the events (no lock table has them).
//   abandoned  a leaver takes mutex A and ends without releasing it; a taker gets A (abandoned) and B in one wait for all
//            of them (WaitForMultipleObjects, bWaitAll): both are its. Then it waits for C, which a holder has, while the
//            holder waits for B: a deadlock of 2 (the abandoned end must not hide that
//            the taker got B too).
//   deep     two clerks take two locks in opposite orders, three calls below their thread's function: a deadlock of 2 in a
//            function that can be hidden while its callers are shown.
//   crowded  two porters take two SRW locks in opposite orders. From then on a passer-by takes and releases other ones that
//            have the same place in the runtime's lock table as the two: these keep their owners, a deadlock of 2.
//   deadlocks --what ring|handoff|pool|pairs|mutexes|abandoned|deep|crowded [--rounds <n>] [--pause <us>] [--runtime <seconds>]

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <thread>
#include <vector>

namespace deadlocks
{
    const ULONGLONG kStart = GetTickCount64();
    bool itIsTime() { return GetTickCount64() - kStart > 3000; }

    // ---- ring
    constexpr int kPhilosophers = 12;

    struct Table
    {
        CRITICAL_SECTION forks[kPhilosophers];
        std::atomic<int> taken{ 0 }; // the philosophers with a left fork, once it is time
        Table() { for (auto& f : forks) InitializeCriticalSection(&f); }
    };

    class Philosopher
    {
    public:
        Philosopher(Table& table, int seat) : m_table(table), m_seat(seat) {}

        void dine()
        {
            for (;;)
            {
                Sleep(5 + m_seat);
                eat(itIsTime());
            }
        }

    private:
        void eat(bool allAtOnce)
        {
            // In an order without a deadlock: the lower fork first. All at once: the left one first.
            int left = m_seat, right = (m_seat + 1) % kPhilosophers;
            const bool swap = !allAtOnce && right < left;
            EnterCriticalSection(&m_table.forks[swap ? right : left]);
            if (allAtOnce)
                for (++m_table.taken; m_table.taken < kPhilosophers;)
                    Sleep(1);
            EnterCriticalSection(&m_table.forks[swap ? left : right]);
            LeaveCriticalSection(&m_table.forks[right]);
            LeaveCriticalSection(&m_table.forks[left]);
        }

        Table& m_table;
        int m_seat;
    };

    class Guest
    {
    public:
        explicit Guest(Table& table) : m_table(table) {}
        void borrow()
        {
            for (;;)
            {
                Sleep(20);
                if (itIsTime())
                    Sleep(1000); // the forks are all taken by then
                EnterCriticalSection(&m_table.forks[0]);
                LeaveCriticalSection(&m_table.forks[0]);
            }
        }

    private:
        Table& m_table;
    };

    // ---- mutexes
    constexpr int kDiners = 5;

    struct MutexTable
    {
        HANDLE forks[kDiners];
        std::atomic<int> taken{ 0 };
        MutexTable()
        {
            // Unnamed, named (wide and narrow), and one opened again by its name: all kinds of making one.
            forks[0] = CreateMutexW(nullptr, FALSE, nullptr);
            forks[1] = CreateMutexW(nullptr, FALSE, L"Local\\lv_deadlocks_fork1");
            forks[2] = CreateMutexA(nullptr, FALSE, "Local\\lv_deadlocks_fork2");
            forks[3] = CreateMutexExW(nullptr, nullptr, 0, MUTEX_ALL_ACCESS);
            HANDLE made = CreateMutexW(nullptr, FALSE, L"Local\\lv_deadlocks_fork4");
            forks[4] = OpenMutexW(SYNCHRONIZE | MUTEX_MODIFY_STATE, FALSE, L"Local\\lv_deadlocks_fork4");
            CloseHandle(made);
        }
    };

    class MutexDiner
    {
    public:
        MutexDiner(MutexTable& table, int seat) : m_table(table), m_seat(seat) {}

        void dine()
        {
            for (;;)
            {
                Sleep(5 + m_seat);
                eat(itIsTime());
            }
        }

    private:
        void eat(bool allAtOnce)
        {
            int left = m_seat, right = (m_seat + 1) % kDiners;
            const bool swap = !allAtOnce && right < left;
            WaitForSingleObject(m_table.forks[swap ? right : left], INFINITE);
            if (allAtOnce)
                for (++m_table.taken; m_table.taken < kDiners;)
                    Sleep(1);
            WaitForSingleObject(m_table.forks[swap ? left : right], INFINITE);
            ReleaseMutex(m_table.forks[right]);
            ReleaseMutex(m_table.forks[left]);
        }

        MutexTable& m_table;
        int m_seat;
    };

    class MutexGuest
    {
    public:
        explicit MutexGuest(MutexTable& table) : m_table(table) {}
        void borrow()
        {
            for (;;)
            {
                Sleep(20);
                if (itIsTime())
                    Sleep(1000); // the forks are all taken by then
                WaitForSingleObject(m_table.forks[0], INFINITE);
                ReleaseMutex(m_table.forks[0]);
            }
        }

    private:
        MutexTable& m_table;
    };

    // ---- abandoned
    struct Abandoned
    {
        HANDLE a = CreateMutexW(nullptr, FALSE, nullptr), b = CreateMutexW(nullptr, FALSE, nullptr), c = CreateMutexW(nullptr, FALSE, nullptr);
        HANDLE cTaken = CreateEventW(nullptr, TRUE, FALSE, nullptr), bothTaken = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    };

    class Leaver
    {
    public:
        explicit Leaver(Abandoned& m) : m_m(m) {}
        void run() { WaitForSingleObject(m_m.a, INFINITE); } // ends with A: abandoned

    private:
        Abandoned& m_m;
    };

    class Taker
    {
    public:
        explicit Taker(Abandoned& m) : m_m(m) {}
        void run()
        {
            while (!itIsTime())
                Sleep(10);
            HANDLE both[] = { m_m.a, m_m.b };
            const DWORD got = WaitForMultipleObjects(2, both, TRUE, INFINITE);
            std::printf("taker: wait for all returned %lu (WAIT_ABANDONED_0 is %lu)\n", got, WAIT_ABANDONED_0);
            std::fflush(stdout);
            SetEvent(m_m.bothTaken);
            WaitForSingleObject(m_m.cTaken, INFINITE);
            WaitForSingleObject(m_m.c, INFINITE); // the holder has it, and waits for B
        }

    private:
        Abandoned& m_m;
    };

    class Holder
    {
    public:
        explicit Holder(Abandoned& m) : m_m(m) {}
        void run()
        {
            WaitForSingleObject(m_m.c, INFINITE);
            WaitForSingleObject(m_m.bothTaken, INFINITE);
            SetEvent(m_m.cTaken);
            WaitForSingleObject(m_m.b, INFINITE); // the taker has it, and waits for C
        }

    private:
        Abandoned& m_m;
    };

    // ---- deep
    struct Office
    {
        CRITICAL_SECTION stamp, book;
        std::atomic<int> taken{ 0 };
        Office() { InitializeCriticalSection(&stamp); InitializeCriticalSection(&book); }
    };

    class Clerk
    {
    public:
        Clerk(Office& office, bool stampFirst) : m_office(office), m_stampFirst(stampFirst) {}
        void run()
        {
            while (!itIsTime())
                Sleep(10);
            serve();
        }

    private:
        void serve() { sign(); }
        void sign()
        {
            EnterCriticalSection(m_stampFirst ? &m_office.stamp : &m_office.book);
            for (++m_office.taken; m_office.taken < 2;)
                Sleep(1);
            EnterCriticalSection(m_stampFirst ? &m_office.book : &m_office.stamp);
        }

        Office& m_office;
        bool m_stampFirst;
    };

    // ---- crowded
    struct Hall
    {
        static constexpr size_t kLocks = 200000;
        std::vector<SRWLOCK> locks = std::vector<SRWLOCK>(kLocks);
        SRWLOCK *front = &locks[0], *back = &locks[1];
        std::vector<SRWLOCK*> others; // three with the place of each of the two
        std::atomic<int> taken{ 0 };
        Hall()
        {
            for (const SRWLOCK* one : { front, back })
                for (size_t i = 2, found = 0; i < kLocks && found < 3; ++i)
                    if (placeOf(&locks[i]) == placeOf(one))
                    {
                        others.push_back(&locks[i]);
                        ++found;
                    }
        }
        // As the runtime's (lv_os.cpp, lock_home).
        static unsigned placeOf(const SRWLOCK* lock) { return static_cast<unsigned>((reinterpret_cast<uint64_t>(lock) * 0x9E3779B97F4A7C15ull) >> 52); }
    };

    class Porter
    {
    public:
        Porter(Hall& hall, bool frontFirst) : m_hall(hall), m_frontFirst(frontFirst) {}
        void run()
        {
            while (!itIsTime())
                Sleep(10);
            AcquireSRWLockExclusive(m_frontFirst ? m_hall.front : m_hall.back);
            for (++m_hall.taken; m_hall.taken < 2;)
                Sleep(1);
            AcquireSRWLockExclusive(m_frontFirst ? m_hall.back : m_hall.front);
        }

    private:
        Hall& m_hall;
        bool m_frontFirst;
    };

    class PasserBy
    {
    public:
        explicit PasserBy(Hall& hall) : m_hall(hall) {}
        void run()
        {
            for (;;)
            {
                Sleep(20);
                if (m_hall.taken == 2)
                    for (SRWLOCK* lock : m_hall.others)
                    {
                        AcquireSRWLockExclusive(lock);
                        ReleaseSRWLockExclusive(lock);
                    }
            }
        }

    private:
        Hall& m_hall;
    };

    // ---- handoff
    struct Stock
    {
        CRITICAL_SECTION a, b;
        HANDLE secondWaits = CreateEventW(nullptr, FALSE, FALSE, nullptr), thirdWaits = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        HANDLE again = CreateSemaphoreW(nullptr, 0, 2, nullptr);
        std::atomic<bool> firstHasA{ false }, secondHasA{ false };
        Stock() { InitializeCriticalSection(&a); InitializeCriticalSection(&b); }
    };

    class First
    {
    public:
        explicit First(Stock& stock) : m_stock(stock) {}
        void run()
        {
            Sleep(3000);
            EnterCriticalSection(&m_stock.a);
            m_stock.firstHasA = true;
            WaitForSingleObject(m_stock.secondWaits, INFINITE);
            Sleep(200); // Second waits for A now
            WaitForSingleObject(m_stock.thirdWaits, INFINITE);
            Sleep(200); // Third too
            LeaveCriticalSection(&m_stock.a);
            for (;;)
                Sleep(100);
        }

    private:
        Stock& m_stock;
    };

    class Second
    {
    public:
        explicit Second(Stock& stock) : m_stock(stock) {}
        void run()
        {
            while (!m_stock.firstHasA)
                Sleep(5);
            SetEvent(m_stock.secondWaits);
            EnterCriticalSection(&m_stock.a);
            m_stock.secondHasA = true;
            std::printf("handoff: Second has A\n");
            EnterCriticalSection(&m_stock.b);
        }

    private:
        Stock& m_stock;
    };

    class Third
    {
    public:
        explicit Third(Stock& stock) : m_stock(stock) {}
        void run()
        {
            EnterCriticalSection(&m_stock.b);
            while (!m_stock.firstHasA)
                Sleep(5);
            Sleep(100); // after Second
            SetEvent(m_stock.thirdWaits);
            EnterCriticalSection(&m_stock.a);
            std::printf("handoff: Third got A first, no deadlock\n"); // (a critical section wakes its waiters in turn)
        }

    private:
        Stock& m_stock;
    };

    // ---- pool
    struct Desk
    {
        HANDLE question[2] = { CreateEventW(nullptr, FALSE, FALSE, nullptr), CreateEventW(nullptr, FALSE, FALSE, nullptr) };
        HANDLE answer = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    };

    class Worker
    {
    public:
        Worker(Desk& desk, int number) : m_desk(desk), m_number(number) {}
        void work()
        {
            for (;;)
            {
                WaitForSingleObject(m_desk.question[m_number], INFINITE);
                compute();
                SetEvent(m_desk.answer);
            }
        }

    private:
        void compute()
        {
            while (itIsTime())
                YieldProcessor();
        }

        Desk& m_desk;
        int m_number;
    };

    class Client
    {
    public:
        explicit Client(Desk& desk) : m_desk(desk) {}
        void run()
        {
            for (int n = 0;; ++n)
            {
                Sleep(5);
                ask(n % 2);
            }
        }

    private:
        void ask(int worker)
        {
            SetEvent(m_desk.question[worker]);
            WaitForSingleObject(m_desk.answer, INFINITE);
        }

        Desk& m_desk;
    };

    // ---- pairs
    struct Pair
    {
        HANDLE question = CreateEventW(nullptr, FALSE, FALSE, nullptr), answer = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        int rounds = 200000, pause = 0;
    };

    class Asker
    {
    public:
        explicit Asker(Pair& pair) : m_pair(pair) {}
        void run()
        {
            for (int n = 0; n <= m_pair.rounds; ++n)
            {
                const ULONGLONG until = now() + m_pair.pause;
                while (m_pair.pause > 0 && now() < until)
                    YieldProcessor();
                ask();
            }
        }

    private:
        static ULONGLONG now() // us
        {
            LARGE_INTEGER count, frequency;
            QueryPerformanceCounter(&count);
            QueryPerformanceFrequency(&frequency);
            return count.QuadPart * 1000000 / frequency.QuadPart;
        }

        void ask()
        {
            SetEvent(m_pair.question);
            WaitForSingleObject(m_pair.answer, INFINITE);
        }

        Pair& m_pair;
    };

    class Answerer
    {
    public:
        explicit Answerer(Pair& pair) : m_pair(pair) {}
        void run()
        {
            for (int n = 0;; ++n)
                answer(n < m_pair.rounds);
        }

    private:
        void answer(bool remembered)
        {
            WaitForSingleObject(m_pair.question, INFINITE);
            if (remembered)
                SetEvent(m_pair.answer);
        }

        Pair& m_pair;
    };
}

int main(int argc, char** argv)
{
    using namespace deadlocks;
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    std::string_view what = "ring";
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--what")
            what = argv[i + 1];
    static Table table;
    static Stock stock;
    static Desk desk;
    static Pair pair;
    for (int i = 1; i + 1 < argc; ++i)
    {
        if (std::string_view(argv[i]) == "--rounds")
            pair.rounds = std::atoi(argv[i + 1]);
        if (std::string_view(argv[i]) == "--pause")
            pair.pause = std::atoi(argv[i + 1]);
    }
    std::vector<std::thread> threads;
    if (what == "ring")
    {
        for (int i = 0; i < kPhilosophers; ++i)
            threads.emplace_back([i] { Philosopher(table, i).dine(); });
        threads.emplace_back([] { Guest(table).borrow(); });
    }
    else if (what == "handoff")
    {
        threads.emplace_back([] { First(stock).run(); });
        threads.emplace_back([] { Second(stock).run(); });
        threads.emplace_back([] { Third(stock).run(); });
    }
    else if (what == "pool")
    {
        threads.emplace_back([] { Worker(desk, 0).work(); });
        threads.emplace_back([] { Worker(desk, 1).work(); });
        threads.emplace_back([] { Client(desk).run(); });
    }
    else if (what == "pairs")
    {
        threads.emplace_back([] { Asker(pair).run(); });
        threads.emplace_back([] { Answerer(pair).run(); });
    }
    else if (what == "mutexes")
    {
        static MutexTable mutexes;
        for (int i = 0; i < kDiners; ++i)
            threads.emplace_back([i] { MutexDiner(mutexes, i).dine(); });
        threads.emplace_back([] { MutexGuest(mutexes).borrow(); });
    }
    else if (what == "abandoned")
    {
        static Abandoned abandoned;
        std::thread([] { Leaver(abandoned).run(); }).join();
        threads.emplace_back([] { Taker(abandoned).run(); });
        threads.emplace_back([] { Holder(abandoned).run(); });
    }
    else if (what == "deep")
    {
        static Office office;
        threads.emplace_back([] { Clerk(office, true).run(); });
        threads.emplace_back([] { Clerk(office, false).run(); });
    }
    else if (what == "crowded")
    {
        static Hall hall;
        threads.emplace_back([] { Porter(hall, true).run(); });
        threads.emplace_back([] { Porter(hall, false).run(); });
        threads.emplace_back([] { PasserBy(hall).run(); });
    }
    else
    {
        std::printf("deadlocks --what ring|handoff|pool|pairs|mutexes|abandoned|deep|crowded\n");
        return 1;
    }
    Sleep(DWORD(runtime * 1000));
    std::fflush(stdout);
    ExitProcess(0); // the threads wait for each other: not joined
}
