// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// pools: work given to the Windows thread pool in each way a program does, from threads of its own:
//   Dispatcher  a work object (CreateThreadpoolWork) submitted every 10 ms (SubmitThreadpoolWork): Jobs::OnWork
//   Uploader    TrySubmitThreadpoolCallback every 30 ms: Uploader::OnUpload
//   Sampler     QueueUserWorkItem every 50 ms: Sampler::OnSample
//   Ticker      a thread pool timer every 100 ms: Ticker::OnTick (not submitted by a thread: no link)
//               and another one in a pool of its own (CreateThreadpool): its thread runs nothing but that callback
//   Watcher     a thread pool wait for an event main sets every 100 ms, in another pool of its own: Watcher::OnSignal, which
//               never runs on a thread that got work from a thread (as an I/O callback)
//   Drain       one function that is a callback of the pool once (QueueUserWorkItem) and a thread's function (CreateThread)
//   Churn       three work objects made, submitted and closed every 10 ms (15 ms: the timer's resolution), one each way: closed after its callback ran
//               (WaitForThreadpoolWorkCallbacks), closed by its own callback, and closed with its cleanup group
//               (CloseThreadpoolCleanupGroupMembers), half of them cancelled before they ran. Far more objects than
//               the runtime has entries for: an entry is taken over when the pool makes a new object at a freed
//               one's address, or the links stop. Also a one-time callback in the cleanup group (OnGroupedOnce,
//               cancelled with it every other round), and a group with a cancel callback (OnCancelled), which must get
//               the program's data for each object it cancels (exit code 3 if not: the runtime gave it its own).
//   --runtime S  seconds to run (default 3600)

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <thread>

using namespace std::chrono_literals;

namespace pools
{
    std::atomic<bool> g_stop{ false };
    std::atomic<long long> g_wrongData{ 0 }; // a cancel callback got other data than the program gave

    // A little work, so that a callback has a call below it.
    long long Compute(int n)
    {
        long long sum = 0;
        for (int i = 0; i < 2000 + n % 100; ++i)
            sum += i % 7;
        return sum;
    }

    class Jobs
    {
    public:
        static void CALLBACK OnWork(PTP_CALLBACK_INSTANCE, void* self, PTP_WORK)
        {
            static_cast<Jobs*>(self)->m_done += Compute(static_cast<Jobs*>(self)->m_done.load() % 1000);
        }
        std::atomic<long long> m_done{ 0 };
    };

    class Dispatcher
    {
    public:
        void run()
        {
            Jobs jobs;
            PTP_WORK work = CreateThreadpoolWork(Jobs::OnWork, &jobs, nullptr);
            while (!g_stop)
            {
                SubmitThreadpoolWork(work);
                Sleep(10);
            }
            WaitForThreadpoolWorkCallbacks(work, FALSE);
            CloseThreadpoolWork(work);
        }
    };

    class Uploader
    {
    public:
        static void CALLBACK OnUpload(PTP_CALLBACK_INSTANCE, void* self)
        {
            static_cast<Uploader*>(self)->m_sent += Compute(7);
        }
        void run()
        {
            while (!g_stop)
            {
                TrySubmitThreadpoolCallback(OnUpload, this, nullptr);
                Sleep(30);
            }
        }
        std::atomic<long long> m_sent{ 0 };
    };

    class Sampler
    {
    public:
        static DWORD WINAPI OnSample(void* self)
        {
            static_cast<Sampler*>(self)->m_samples += Compute(3);
            return 0;
        }
        void run()
        {
            while (!g_stop)
            {
                QueueUserWorkItem(OnSample, this, WT_EXECUTEDEFAULT);
                Sleep(50);
            }
        }
        std::atomic<long long> m_samples{ 0 };
    };

    class Ticker
    {
    public:
        static void CALLBACK OnTick(PTP_CALLBACK_INSTANCE, void* self, PTP_TIMER)
        {
            static_cast<Ticker*>(self)->m_ticks += Compute(1);
        }
        void start(PTP_CALLBACK_ENVIRON environment = nullptr)
        {
            m_timer = CreateThreadpoolTimer(OnTick, this, environment);
            FILETIME due;
            ULARGE_INTEGER t;
            t.QuadPart = static_cast<ULONGLONG>(-100 * 10000LL); // 100 ms from now
            due.dwLowDateTime = t.LowPart;
            due.dwHighDateTime = t.HighPart;
            SetThreadpoolTimer(m_timer, &due, 100, 0);
        }
        void stop()
        {
            SetThreadpoolTimer(m_timer, nullptr, 0, 0);
            WaitForThreadpoolTimerCallbacks(m_timer, TRUE);
            CloseThreadpoolTimer(m_timer);
        }
        PTP_TIMER m_timer = nullptr;
        std::atomic<long long> m_ticks{ 0 };
    };

    class Watcher
    {
    public:
        static void CALLBACK OnSignal(PTP_CALLBACK_INSTANCE, void* self, PTP_WAIT wait, TP_WAIT_RESULT)
        {
            Watcher& watcher = *static_cast<Watcher*>(self);
            watcher.m_signals += Compute(2);
            SetThreadpoolWait(wait, watcher.m_event, nullptr); // once per call
        }
        void start(PTP_CALLBACK_ENVIRON environment)
        {
            m_wait = CreateThreadpoolWait(OnSignal, this, environment);
            SetThreadpoolWait(m_wait, m_event, nullptr);
        }
        void stop()
        {
            // Twice: a callback that runs meanwhile sets the wait again.
            for (int i = 0; i < 2; ++i)
            {
                SetThreadpoolWait(m_wait, nullptr, nullptr);
                WaitForThreadpoolWaitCallbacks(m_wait, TRUE);
            }
            CloseThreadpoolWait(m_wait);
            CloseHandle(m_event);
        }
        HANDLE m_event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        PTP_WAIT m_wait = nullptr;
        std::atomic<long long> m_signals{ 0 };
    };

    class Drain
    {
    public:
        static DWORD WINAPI OnDrain(void* asThread)
        {
            do
            {
                Compute(5);
                Sleep(asThread ? 100 : 0);
            } while (asThread && !g_stop);
            return 0;
        }
    };

    class Churn
    {
    public:
        static void CALLBACK OnOnce(PTP_CALLBACK_INSTANCE, void* self, PTP_WORK)
        {
            static_cast<Churn*>(self)->m_runs++;
        }
        // Closes its own work object.
        static void CALLBACK OnOnceAndClose(PTP_CALLBACK_INSTANCE, void* self, PTP_WORK work)
        {
            static_cast<Churn*>(self)->m_runs++;
            CloseThreadpoolWork(work);
        }
        static void CALLBACK OnGroupedOnce(PTP_CALLBACK_INSTANCE, void* self)
        {
            static_cast<Churn*>(self)->m_runs++;
        }
        // A cleanup group's cancel callback: each object's data, and the data given to CloseThreadpoolCleanupGroupMembers.
        static void CALLBACK OnCancelled(void* objectData, void* cleanupData)
        {
            if (objectData != cleanupData)
                g_wrongData++;
            else
                static_cast<Churn*>(cleanupData)->m_cancelled++;
        }
        void run()
        {
            TP_CALLBACK_ENVIRON environment;
            InitializeThreadpoolEnvironment(&environment);
            for (int round = 0; !g_stop; ++round)
            {
                const bool cancel = round % 2 == 0; // every other round cancels what did not start yet
                // Closed after its callback ran (or was cancelled).
                PTP_WORK work = CreateThreadpoolWork(OnOnce, this, nullptr);
                SubmitThreadpoolWork(work);
                WaitForThreadpoolWorkCallbacks(work, cancel);
                CloseThreadpoolWork(work);
                // Closed by its own callback.
                SubmitThreadpoolWork(CreateThreadpoolWork(OnOnceAndClose, this, nullptr));
                // Closed with its cleanup group, submitted twice.
                PTP_CLEANUP_GROUP group = CreateThreadpoolCleanupGroup();
                SetThreadpoolCallbackCleanupGroup(&environment, group, nullptr);
                PTP_WORK grouped = CreateThreadpoolWork(OnOnce, this, &environment);
                SubmitThreadpoolWork(grouped);
                SubmitThreadpoolWork(grouped);
                TrySubmitThreadpoolCallback(OnGroupedOnce, this, &environment);
                CloseThreadpoolCleanupGroupMembers(group, cancel, nullptr);
                CloseThreadpoolCleanupGroup(group);
                // A group with a cancel callback, cancelled at once: what did not start yet is cancelled there.
                PTP_CLEANUP_GROUP watched = CreateThreadpoolCleanupGroup();
                SetThreadpoolCallbackCleanupGroup(&environment, watched, OnCancelled);
                PTP_WORK more = CreateThreadpoolWork(OnOnce, this, &environment);
                SubmitThreadpoolWork(more);
                TrySubmitThreadpoolCallback(OnGroupedOnce, this, &environment);
                CloseThreadpoolCleanupGroupMembers(watched, TRUE, this);
                CloseThreadpoolCleanupGroup(watched);
                Sleep(10);
            }
            DestroyThreadpoolEnvironment(&environment);
        }
        std::atomic<long long> m_runs{ 0 };
        std::atomic<long long> m_cancelled{ 0 };
    };
}

int main(int argc, char** argv)
{
    int seconds = 3600;
    for (int i = 1; i < argc; ++i)
        if (!strcmp(argv[i], "--runtime") && i + 1 < argc)
            seconds = atoi(argv[++i]);
    pools::Dispatcher dispatcher;
    pools::Uploader uploader;
    pools::Sampler sampler;
    pools::Ticker ticker;
    pools::Churn churn;
    ticker.start();
    pools::Ticker alone;
    TP_CALLBACK_ENVIRON aloneEnvironment;
    InitializeThreadpoolEnvironment(&aloneEnvironment);
    PTP_POOL alonePool = CreateThreadpool(nullptr);
    SetThreadpoolThreadMaximum(alonePool, 1);
    SetThreadpoolThreadMinimum(alonePool, 1);
    SetThreadpoolCallbackPool(&aloneEnvironment, alonePool);
    alone.start(&aloneEnvironment);
    pools::Watcher watcher;
    TP_CALLBACK_ENVIRON watchEnvironment;
    InitializeThreadpoolEnvironment(&watchEnvironment);
    PTP_POOL watchPool = CreateThreadpool(nullptr);
    SetThreadpoolThreadMaximum(watchPool, 1);
    SetThreadpoolCallbackPool(&watchEnvironment, watchPool);
    watcher.start(&watchEnvironment);
    QueueUserWorkItem(pools::Drain::OnDrain, nullptr, WT_EXECUTEDEFAULT);
    HANDLE drain = CreateThread(nullptr, 0, pools::Drain::OnDrain, &ticker, 0, nullptr);
    std::thread t1([&] { dispatcher.run(); });
    std::thread t2([&] { uploader.run(); });
    std::thread t3([&] { sampler.run(); });
    std::thread t4([&] { churn.run(); });
    printf("pools running for %d s\n", seconds);
    fflush(stdout);
    for (int i = 0; i < seconds * 10 && !pools::g_stop; ++i)
    {
        SetEvent(watcher.m_event);
        Sleep(100);
    }
    pools::g_stop = true;
    t1.join();
    t2.join();
    t3.join();
    t4.join();
    ticker.stop();
    alone.stop();
    watcher.stop();
    CloseThreadpool(watchPool);
    DestroyThreadpoolEnvironment(&watchEnvironment);
    CloseThreadpool(alonePool);
    DestroyThreadpoolEnvironment(&aloneEnvironment);
    WaitForSingleObject(drain, INFINITE);
    CloseHandle(drain);
    Sleep(200); // the last one-time callbacks
    printf("churn runs %lld (cancelled %lld), uploads %lld, samples %lld, ticks %lld\n", churn.m_runs.load(), churn.m_cancelled.load(),
        uploader.m_sent.load(), sampler.m_samples.load(), ticker.m_ticks.load());
    if (pools::g_wrongData)
        printf("a cancel callback got other data than the program gave: %lld times\n", pools::g_wrongData.load());
    return pools::g_wrongData ? 3 : 0;
}
