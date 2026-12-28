// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// shortthreads: many short-lived threads, as a server with a thread per connection. An acceptor
// starts a ConnectionHandler thread every --every ms (default 30): it logs in, then makes a few
// requests (a query, or now and then a download), each a job for one worker thread (an event per
// job), and ends after --life-min..--life-max ms (default 100..600). So about 30 new threads a
// second, 10..20 alive at a time, thousands per minute; the thread ids repeat as Windows reuses
// them. With --burst N, every 10 s N threads start at once (more than the runtime's 512 slots with
// a large N: the threads above it are not recorded).

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <deque>
#include <mutex>
#include <random>
#include <string_view>
#include <thread>

namespace server
{
    // One worker does the requests of all connections.
    class Worker
    {
    public:
        struct Job
        {
            int cost = 0;
            HANDLE done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            ~Job() { CloseHandle(done); }
        };

        void submit(Job* job)
        {
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                m_jobs.push_back(job);
            }
            m_wake.notify_one();
        }

        void run(const std::atomic<bool>& stop)
        {
            std::unique_lock<std::mutex> lock(m_mutex);
            while (!stop)
            {
                m_wake.wait_for(lock, std::chrono::milliseconds(200));
                while (!m_jobs.empty())
                {
                    Job* job = m_jobs.front();
                    m_jobs.pop_front();
                    lock.unlock();
                    serve(job);
                    lock.lock();
                }
            }
        }

    private:
        void serve(Job* job)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(job->cost));
            SetEvent(job->done);
        }

        std::mutex m_mutex;
        std::condition_variable m_wake;
        std::deque<Job*> m_jobs;
    };

    // A connection's thread: login, a few requests, then it ends.
    class ConnectionHandler
    {
    public:
        ConnectionHandler(Worker& worker, int lifeMs, unsigned seed) : m_worker(worker), m_lifeMs(lifeMs), m_engine(seed) {}

        void run()
        {
            login();
            const auto end = std::chrono::steady_clock::now() + std::chrono::milliseconds(m_lifeMs);
            while (std::chrono::steady_clock::now() < end)
            {
                if (std::uniform_int_distribution<int>(0, 9)(m_engine) == 0)
                    download();
                else
                    query();
                std::this_thread::sleep_for(std::chrono::milliseconds(std::uniform_int_distribution<int>(10, 60)(m_engine)));
            }
            logout();
        }

    private:
        void login() { request(5); }
        void query() { request(2); }
        void download() { request(15); }
        void logout() { std::this_thread::sleep_for(std::chrono::milliseconds(2)); }

        void request(int cost)
        {
            Worker::Job job;
            job.cost = cost;
            m_worker.submit(&job);
            WaitForSingleObject(job.done, INFINITE);
        }

        Worker& m_worker;
        int m_lifeMs;
        std::mt19937 m_engine;
    };

    // Starts a handler thread per connection (detached, as servers often do).
    class Acceptor
    {
    public:
        Acceptor(Worker& worker, int everyMs, int lifeMin, int lifeMax, int burst)
            : m_worker(worker), m_everyMs(everyMs), m_lifeMin(lifeMin), m_lifeMax(lifeMax), m_burst(burst) {}

        void run(const std::atomic<bool>& stop)
        {
            std::mt19937 engine(42);
            auto nextBurst = std::chrono::steady_clock::now() + std::chrono::seconds(10);
            while (!stop)
            {
                accept(std::uniform_int_distribution<int>(m_lifeMin, m_lifeMax)(engine), engine());
                if (m_burst > 0 && std::chrono::steady_clock::now() >= nextBurst)
                {
                    for (int i = 0; i < m_burst; ++i)
                        accept(m_lifeMax, engine());
                    nextBurst += std::chrono::seconds(10);
                }
                std::this_thread::sleep_for(std::chrono::milliseconds(m_everyMs));
            }
        }

        // Waits until the handlers have ended.
        void drain()
        {
            while (m_alive > 0)
                std::this_thread::sleep_for(std::chrono::milliseconds(20));
        }

    private:
        void accept(int lifeMs, unsigned seed)
        {
            ++m_alive;
            std::thread([this, lifeMs, seed] {
                ConnectionHandler(m_worker, lifeMs, seed).run();
                --m_alive;
            }).detach();
        }

        Worker& m_worker;
        int m_everyMs, m_lifeMin, m_lifeMax, m_burst;
        std::atomic<int> m_alive{ 0 };
    };
}

static int optionOf(int argc, char** argv, const char* name, int fallback)
{
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == name)
            return std::atoi(argv[i + 1]);
    return fallback;
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    const int every = optionOf(argc, argv, "--every", 30), lifeMin = optionOf(argc, argv, "--life-min", 100),
        lifeMax = optionOf(argc, argv, "--life-max", 600), burst = optionOf(argc, argv, "--burst", 0);
    std::printf("shortthreads: %.0f s, a thread every %d ms living %d..%d ms, burst %d\n", runtime, every, lifeMin, lifeMax, burst);

    server::Worker worker;
    server::Acceptor acceptor(worker, every, lifeMin, lifeMax, burst);
    std::atomic<bool> stop{ false }, workerStop{ false };
    std::thread workerThread([&] { worker.run(workerStop); });
    std::thread acceptorThread([&] { acceptor.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    acceptorThread.join();
    acceptor.drain();
    workerStop = true;
    workerThread.join();
    return 0;
}
