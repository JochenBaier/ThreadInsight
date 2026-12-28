// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#define DBCLIENT_EXPORTS
#include "dbclient.h"
#include "meter.h"
#include "tally.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <deque>
#include <mutex>
#include <thread>

namespace
{
    void Meter::rest() { m_ticks = m_ticks / 2; }
}

// The same function as legacy.dll's poll thread (as if both DLLs linked one static library): two
// thread kinds, told apart by their modules ("Poll [dbclient]", "Poll [legacy]"), not one.
namespace legacy
{
    namespace
    {
        std::atomic<int> g_polls{ 0 };

        DWORD WINAPI Poll(void*)
        {
            tally::Tally<int> polls;
            tally::Tally<double> seconds;
            Meter meter;
            long notes = 0;
            for (;;)
            {
                Sleep(150);
                g_polls = g_polls + 1;
                polls.add(1);
                seconds.add(0.15);
                tally::note(notes);
                meter.tick();
                meter.rest();
            }
        }
    }
}

namespace db
{
    namespace
    {
        struct Job
        {
            int rows = 0;
            HANDLE done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            ~Job() { CloseHandle(done); }
        };

        // The connection to the database: one request at a time (2..5 ms each).
        class Connection
        {
        public:
            void exchange(Job& job)
            {
                std::this_thread::sleep_for(std::chrono::milliseconds(2 + job.rows % 4));
                job.rows *= 2;
            }
        };
    }

    struct Client::Impl
    {
        std::mutex mutex;
        std::deque<Job*> jobs;
        HANDLE wake = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        std::atomic<bool> stop{ false };
        Connection connection;
        std::thread worker;

        Impl() : worker([this] { run(); }) { CloseHandle(CreateThread(nullptr, 0, legacy::Poll, nullptr, 0, nullptr)); }
        ~Impl()
        {
            stop = true;
            SetEvent(wake);
            worker.join();
            CloseHandle(wake);
        }

        // The client's worker thread (named).
        void run()
        {
            SetThreadDescription(GetCurrentThread(), L"DbWorker");
            while (!stop)
            {
                WaitForSingleObject(wake, 200);
                for (;;)
                {
                    Job* job = nullptr;
                    {
                        std::lock_guard<std::mutex> lock(mutex);
                        if (jobs.empty())
                            break;
                        job = jobs.front();
                        jobs.pop_front();
                    }
                    connection.exchange(*job);
                    SetEvent(job->done);
                }
            }
        }

        int submit(int n)
        {
            Job job;
            job.rows = n;
            {
                std::lock_guard<std::mutex> lock(mutex);
                jobs.push_back(&job);
            }
            SetEvent(wake);
            WaitForSingleObject(job.done, INFINITE);
            return job.rows;
        }
    };

    Client::Client() : m_impl(new Impl) {}
    Client::~Client() { delete m_impl; }
    int Client::fetchRows(int n) { return m_impl->submit(n); }
}
