// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// syncwaits: Windows waits the viewer once missed, each between two threads of this program:
// - a mutex handed back and forth (WaitForSingleObject on it, ReleaseMutex), also taken twice (recursive) and
//   released by a thread that does not own it (fails);
// - a request and its answer with SignalObjectAndWait (signals the request, waits for the answer in one call);
// - a periodic waitable timer that drives a ticker;
// - a one-shot timer set again each round (SetWaitableTimerEx);
// - APCs: the ticker and a reporter queue work to a worker that sleeps alertable (SleepEx(INFINITE, TRUE)), one at a
//   time and two at once; the worker queues one to itself now and then, and a timer's completion routine runs there too
//   (neither is another thread's wake).
//   syncwaits [--runtime <seconds>] [--rearm-after <seconds>]   (rearm: the timer every 30 ms instead of 20 from then)

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <string_view>
#include <thread>

namespace syncwaits
{
    double compute(int n)
    {
        volatile double x = 0;
        for (int i = 0; i < n; ++i)
            x = x + 1.0 / (i + 1);
        return x;
    }

    // Two threads take turns with one mutex.
    class Ledger
    {
    public:
        Ledger() : m_mutex(CreateMutexW(nullptr, FALSE, nullptr)) {}
        ~Ledger() { CloseHandle(m_mutex); }

        void book(int round)
        {
            WaitForSingleObject(m_mutex, INFINITE);
            m_total += compute(20000);
            ReleaseMutex(m_mutex);
            if (round % 50 == 0)
                ReleaseMutex(m_mutex); // not owned any more: fails (ERROR_NOT_OWNER)
        }

        void audit(int round)
        {
            WaitForSingleObject(m_mutex, INFINITE);
            if (round % 10 == 0)
            {
                WaitForSingleObject(m_mutex, INFINITE); // taken again by its owner: returns at once
                m_total -= compute(5000);
                ReleaseMutex(m_mutex); // still owned
            }
            m_total -= compute(10000);
            ReleaseMutex(m_mutex);
        }

    private:
        HANDLE m_mutex;
        double m_total = 0;
    };

    class Booker
    {
    public:
        explicit Booker(Ledger& ledger) : m_ledger(ledger) {}
        void run(const std::atomic<bool>& stop)
        {
            for (int round = 1; !stop; ++round)
            {
                m_ledger.book(round);
                Sleep(3);
            }
        }

    private:
        Ledger& m_ledger;
    };

    class Auditor
    {
    public:
        explicit Auditor(Ledger& ledger) : m_ledger(ledger) {}
        void run(const std::atomic<bool>& stop)
        {
            for (int round = 1; !stop; ++round)
            {
                m_ledger.audit(round);
                Sleep(4);
            }
        }

    private:
        Ledger& m_ledger;
    };

    // A request and its answer: the requester signals and waits in one call.
    struct Channel
    {
        HANDLE request = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        HANDLE answer = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        std::atomic<bool> closed{ false };
    };

    class Requester
    {
    public:
        explicit Requester(Channel& channel) : m_channel(channel) {}
        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                prepare();
                SignalObjectAndWait(m_channel.request, m_channel.answer, 1000, FALSE);
                Sleep(10);
            }
        }

    private:
        void prepare() { compute(5000); }
        Channel& m_channel;
    };

    class Responder
    {
    public:
        explicit Responder(Channel& channel) : m_channel(channel) {}
        void run()
        {
            for (;;)
            {
                WaitForSingleObject(m_channel.request, INFINITE);
                if (m_channel.closed)
                    return;
                answer();
                SetEvent(m_channel.answer);
            }
        }

    private:
        void answer() { compute(60000); }
        Channel& m_channel;
    };

    // Work queued as APCs: runs inside the worker's alertable SleepEx.
    class ApcWorker
    {
    public:
        void run(const std::atomic<bool>& stop)
        {
            // Its own timer with a completion routine: an APC too, run in its SleepEx, queued by no thread.
            HANDLE timer = CreateWaitableTimerW(nullptr, FALSE, nullptr);
            LARGE_INTEGER due;
            due.QuadPart = -250 * 10000LL;
            SetWaitableTimer(timer, &due, 250, onTimer, nullptr, FALSE);
            while (!stop)
                SleepEx(INFINITE, TRUE); // returns after the APCs it ran
            CancelWaitableTimer(timer);
            CloseHandle(timer);
        }

        static void CALLBACK work(ULONG_PTR tick)
        {
            compute(static_cast<int>(10000 + tick % 7 * 1000));
            if (tick % 20 == 0)
                QueueUserAPC(followUp, GetCurrentThread(), tick); // to itself: runs in its next SleepEx
        }

        static void CALLBACK report(ULONG_PTR round) { compute(static_cast<int>(4000 + round % 5 * 500)); }
        static void CALLBACK followUp(ULONG_PTR tick) { compute(static_cast<int>(2000 + tick % 3 * 100)); }
        static void CALLBACK onTimer(LPVOID, DWORD, DWORD) { compute(1500); }
        static void CALLBACK wake(ULONG_PTR) {}
    };

    // A second thread queuing APCs to the worker.
    class Reporter
    {
    public:
        explicit Reporter(HANDLE worker) : m_worker(worker) {}
        void run(const std::atomic<bool>& stop)
        {
            for (ULONG_PTR round = 1; !stop; ++round)
            {
                Sleep(70);
                QueueUserAPC(ApcWorker::report, m_worker, round);
            }
        }

    private:
        HANDLE m_worker;
    };

    // A one-shot timer, set again each round (SetWaitableTimerEx).
    class Reminder
    {
    public:
        void run(const std::atomic<bool>& stop)
        {
            HANDLE timer = CreateWaitableTimerExW(nullptr, nullptr, 0, TIMER_ALL_ACCESS);
            while (!stop)
            {
                LARGE_INTEGER due;
                due.QuadPart = -100 * 10000LL;
                SetWaitableTimerEx(timer, &due, 0, nullptr, nullptr, nullptr, 0);
                WaitForSingleObject(timer, INFINITE);
                remind();
            }
            CloseHandle(timer);
        }

    private:
        void remind() { compute(2000); }
    };

    class Ticker
    {
    public:
        Ticker(HANDLE worker, double rearmAfter) : m_worker(worker), m_rearmAfter(rearmAfter) {}

        void run(const std::atomic<bool>& stop)
        {
            HANDLE timer = CreateWaitableTimerW(nullptr, FALSE, nullptr);
            arm(timer, 20);
            const auto start = std::chrono::steady_clock::now();
            bool rearmed = false;
            for (ULONG_PTR tick = 1; !stop; ++tick)
            {
                WaitForSingleObject(timer, INFINITE);
                onTick(tick);
                if (!rearmed && m_rearmAfter > 0 && std::chrono::steady_clock::now() - start >= std::chrono::duration<double>(m_rearmAfter))
                {
                    arm(timer, 30);
                    rearmed = true;
                }
            }
            CancelWaitableTimer(timer);
            CloseHandle(timer);
        }

    private:
        static void arm(HANDLE timer, LONG ms)
        {
            LARGE_INTEGER due;
            due.QuadPart = -10000LL * ms;
            SetWaitableTimer(timer, &due, ms, nullptr, nullptr, FALSE);
        }

        void onTick(ULONG_PTR tick)
        {
            compute(3000);
            if (tick % 5 == 0)
                QueueUserAPC(ApcWorker::work, m_worker, tick);
            if (tick % 25 == 0)
                QueueUserAPC(ApcWorker::work, m_worker, tick + 1); // two at once: one SleepEx runs both
        }

        HANDLE m_worker;
        double m_rearmAfter;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    double rearmAfter = 0;
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--rearm-after")
            rearmAfter = std::atof(argv[i + 1]);
    std::printf("syncwaits: mutex, SignalObjectAndWait, waitable timer, APCs; %.0f s\n", runtime);

    std::atomic<bool> stop{ false };
    syncwaits::Ledger ledger;
    syncwaits::Booker booker(ledger);
    syncwaits::Auditor auditor(ledger);
    syncwaits::Channel channel;
    syncwaits::Requester requester(channel);
    syncwaits::Responder responder(channel);
    syncwaits::ApcWorker apcWorker;

    std::thread bookerThread([&] { booker.run(stop); });
    std::thread auditorThread([&] { auditor.run(stop); });
    std::thread responderThread([&] { responder.run(); });
    std::thread requesterThread([&] { requester.run(stop); });
    std::thread workerThread([&] { apcWorker.run(stop); });
    syncwaits::Ticker ticker(workerThread.native_handle(), rearmAfter);
    std::thread tickerThread([&] { ticker.run(stop); });
    syncwaits::Reporter reporter(workerThread.native_handle());
    std::thread reporterThread([&] { reporter.run(stop); });
    syncwaits::Reminder reminder;
    std::thread reminderThread([&] { reminder.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    bookerThread.join();
    auditorThread.join();
    requesterThread.join();
    channel.closed = true;
    SetEvent(channel.request);
    responderThread.join();
    tickerThread.join();
    reporterThread.join();
    reminderThread.join();
    QueueUserAPC(syncwaits::ApcWorker::wake, workerThread.native_handle(), 0); // out of its SleepEx
    workerThread.join();
    std::printf("syncwaits: done\n");
    return 0;
}
