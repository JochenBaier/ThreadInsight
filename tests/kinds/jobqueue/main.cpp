// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// jobqueue: a print queue. Writer threads call Spooler::Submit(): it creates a job and puts it into
// a ring buffer whose size two semaphores guard (WaitForSingleObject on the free slots,
// ReleaseSemaphore on the queued jobs); then Spooler::WaitForJob() waits on the job's event until
// the spooler's worker thread has done it (SetEvent). So the writers' loop makes two calls every
// round, the first with steps of its own: steps of the loop, not different ways through the code
// (the parallel stacks page shows them as rows of one box).
// With --random a writer instead picks one of four print functions each round (a std random number,
// then if / else): alternatives, which the page shows as boxes of their own. With --clerks the
// threads are Clerk objects: started by a std::thread in their constructor, LogOn() first, then
// rounds of one of four print functions picked at random and a random sleep (100..--max-sleep ms,
// default 2000), LogOff() at the end. With --overloads the four print functions are overloads of one
// name: Print(Text), Print(Image), Print(Table), Print(Label) (still four functions, four ways).

#include "work_queue.h"

#include <windows.h>

#include <array>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <memory>
#include <random>
#include <string_view>
#include <thread>
#include <vector>

namespace print
{
    struct Job
    {
        int pages = 0;
        HANDLE done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        ~Job() { CloseHandle(done); }

        void wait() { WaitForSingleObject(done, INFINITE); }
    };

    // A ring of 8 jobs: freeSlots counts the free places, queued the jobs in it.
    class JobQueue
    {
    public:
        JobQueue()
            : m_freeSlots(CreateSemaphoreW(nullptr, 8, 8, nullptr)), m_queued(CreateSemaphoreW(nullptr, 0, 8, nullptr))
        {
            InitializeCriticalSection(&m_lock);
        }
        ~JobQueue()
        {
            CloseHandle(m_freeSlots);
            CloseHandle(m_queued);
            DeleteCriticalSection(&m_lock);
        }

        void push(Job* job)
        {
            WaitForSingleObject(m_freeSlots, INFINITE); // a free place (blocks when 8 jobs are queued)
            EnterCriticalSection(&m_lock);
            m_ring[m_tail++ % m_ring.size()] = job;
            LeaveCriticalSection(&m_lock);
            ReleaseSemaphore(m_queued, 1, nullptr);
        }

        Job* pop(DWORD timeoutMs)
        {
            if (WaitForSingleObject(m_queued, timeoutMs) != WAIT_OBJECT_0)
                return nullptr;
            EnterCriticalSection(&m_lock);
            Job* job = m_ring[m_head++ % m_ring.size()];
            LeaveCriticalSection(&m_lock);
            ReleaseSemaphore(m_freeSlots, 1, nullptr);
            return job;
        }

    private:
        HANDLE m_freeSlots, m_queued;
        CRITICAL_SECTION m_lock;
        std::array<Job*, 8> m_ring{};
        size_t m_head = 0, m_tail = 0;
    };

    class Spooler
    {
    public:
        // Asks for n pages (the job is queued); WaitForJob waits for them.
        Job* Submit(int n)
        {
            auto* job = new Job;
            job->pages = n;
            m_queue.push(job);
            return job;
        }

        int WaitForJob(Job* job)
        {
            job->wait();
            int pages = job->pages;
            delete job;
            return pages;
        }

        // Four print functions, each a job and its wait (for --random).
        int PrintText(int n) { return WaitForJob(Submit(n)); }
        int PrintImage(int n) { return WaitForJob(Submit(n + 1)); }
        int PrintTable(int n) { return WaitForJob(Submit(n + 2)); }
        int PrintLabel(int n) { return WaitForJob(Submit(n + 3)); }

        // The spooler's worker: does the jobs one by one (5 ms each).
        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
                if (Job* job = m_queue.pop(200))
                {
                    printPages(job);
                    SetEvent(job->done);
                }
        }

    private:
        void printPages(Job* job)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(5));
            job->pages *= 2;
        }

        JobQueue m_queue;
    };

    // A thread of the program: prints its pages every 20 ms.
    class Writer
    {
    public:
        Writer(Spooler& spooler, int pages, bool random) : m_spooler(spooler), m_pages(pages), m_random(random), m_engine(pages) {}

        void run(const std::atomic<bool>& stop)
        {
            std::uniform_int_distribution<int> pick(0, 3);
            while (!stop)
            {
                if (!m_random)
                {
                    Job* job = m_spooler.Submit(m_pages);
                    m_sum += m_spooler.WaitForJob(job);
                }
                else
                {
                    // One of four print functions, at random: different ways through the code.
                    int which = pick(m_engine);
                    if (which == 0)
                        m_sum += m_spooler.PrintText(m_pages);
                    else if (which == 1)
                        m_sum += m_spooler.PrintImage(m_pages);
                    else if (which == 2)
                        m_sum += m_spooler.PrintTable(m_pages);
                    else
                        m_sum += m_spooler.PrintLabel(m_pages);
                }
                std::this_thread::sleep_for(std::chrono::milliseconds(20));
            }
        }

    private:
        Spooler& m_spooler;
        int m_pages;
        bool m_random;
        std::mt19937 m_engine;
        long long m_sum = 0;
    };
}

namespace app
{
    // A clerk: its own std::thread, started in the constructor.
    class Clerk
    {
    public:
        Clerk(print::Spooler& spooler, int seed, int maxSleepMs, bool overloads, const std::atomic<bool>& running)
            : m_spooler(spooler), m_engine(seed), m_maxSleepMs(maxSleepMs), m_overloads(overloads), m_running(running), m_thread([this] { run(); })
        {
        }
        ~Clerk() { m_thread.join(); }

    private:
        void run()
        {
            LogOn();
            while (m_running)
            {
                int r = std::uniform_int_distribution<int>(0, 3)(m_engine);
                if (m_overloads)
                {
                    if (r == 0)
                        Print(Text{});
                    else if (r == 1)
                        Print(Image{});
                    else if (r == 2)
                        Print(Table{});
                    else
                        Print(Label{});
                }
                else if (r == 0)
                    Letter();
                else if (r == 1)
                    Photo();
                else if (r == 2)
                    Invoice();
                else
                    Labels();
                int sleepMs = std::uniform_int_distribution<int>(100, m_maxSleepMs)(m_engine);
                std::this_thread::sleep_for(std::chrono::milliseconds(sleepMs));
            }
            LogOff();
        }

        void LogOn() { std::this_thread::sleep_for(std::chrono::milliseconds(50)); }
        void LogOff() { std::this_thread::sleep_for(std::chrono::milliseconds(10)); }
        void Letter() { m_sum += m_spooler.PrintText(1); }
        void Photo() { m_sum += m_spooler.PrintImage(2); }
        void Invoice() { m_sum += m_spooler.PrintTable(3); }
        // Prints in a loop, then waits a little (a loop inside a call: one row with its count).
        void Labels()
        {
            for (int i = 0; i < 10; ++i)
                m_sum += m_spooler.PrintLabel(4);
            Sleep(20);
        }

        struct Text {};
        struct Image {};
        struct Table {};
        struct Label {};
        void Print(Text) { m_sum += m_spooler.PrintText(1); }
        void Print(Image) { m_sum += m_spooler.PrintImage(2); }
        void Print(Table) { m_sum += m_spooler.PrintTable(3); }
        void Print(Label)
        {
            for (int i = 0; i < 10; ++i)
                m_sum += m_spooler.PrintLabel(4);
            Sleep(20);
        }

        print::Spooler& m_spooler;
        std::mt19937 m_engine;
        int m_maxSleepMs;
        bool m_overloads;
        const std::atomic<bool>& m_running;
        long long m_sum = 0;
        std::thread m_thread; // last: the thread starts when the rest is ready
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    bool random = false;
    for (int i = 1; i < argc; ++i)
        random |= std::string_view(argv[i]) == "--random";
    std::printf("jobqueue: %.0f s, 4 writers call Spooler::Submit, one spooler thread\n", runtime);

    print::Spooler spooler;
    bool clerks = false;
    int maxSleepMs = 2000;
    bool overloads = false;
    for (int i = 1; i < argc; ++i)
    {
        clerks |= std::string_view(argv[i]) == "--clerks";
        overloads |= std::string_view(argv[i]) == "--overloads";
        if (std::string_view(argv[i]) == "--max-sleep" && i + 1 < argc)
            maxSleepMs = std::atoi(argv[i + 1]);
    }
    if (clerks)
    {
        std::atomic<bool> running{ true }, spoolerStop{ false };
        std::thread spoolerThread([&] { spooler.run(spoolerStop); });
        {
            std::vector<std::unique_ptr<app::Clerk>> people;
            for (int i = 0; i < 2; ++i)
                people.push_back(std::make_unique<app::Clerk>(spooler, 7 + i, maxSleepMs, overloads, running));
            std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
            running = false;
        } // joins the clerks
        spoolerStop = true;
        spoolerThread.join();
        return 0;
    }
    std::vector<print::Writer> writers;
    for (int i = 0; i < 4; ++i)
        writers.emplace_back(spooler, 10 + i, random);
    std::atomic<bool> stop{ false }, spoolerStop{ false };
    std::thread spoolerThread([&] { spooler.run(spoolerStop); });
    std::vector<std::thread> threads;
    for (auto& p : writers)
        threads.emplace_back([&p, &stop] { p.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    for (auto& t : threads)
        t.join();
    spoolerStop = true; // after the writers: their last jobs are still done
    spoolerThread.join();
    return 0;
}
