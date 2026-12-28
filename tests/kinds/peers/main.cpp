// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// peers: a pool of workers that mostly wake each other. A feeder puts a seed task into the queue
// every second for the first --busy seconds (default 5); each task a worker takes pushes its next
// step back into the queue (and wakes another worker), 200 steps a seed. Then the pool is idle: the
// workers wait far longer than they usually do, woken before by threads of their own kind. That is
// an idle pool, not a deadlock (the viewer called it one: a cycle by kind names).
//   peers [--busy <seconds>] [--runtime <seconds>]

#include "work_queue.h"

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdio>
#include <deque>
#include <mutex>
#include <string_view>
#include <thread>
#include <vector>

namespace peers
{
    struct Task
    {
        int seed = 0;
        int step = 0;
    };

    class Pool
    {
    public:
        void push(Task task)
        {
            {
                std::lock_guard lock(m_mutex);
                m_tasks.push_back(task);
            }
            m_ready.notify_one();
        }

        // Takes tasks until stopped; each one pushes its next step.
        void work(const std::atomic<bool>& stop)
        {
            for (;;)
            {
                Task task;
                {
                    std::unique_lock lock(m_mutex);
                    m_ready.wait(lock, [&] { return !m_tasks.empty() || stop; });
                    if (stop)
                        return;
                    task = m_tasks.front();
                    m_tasks.pop_front();
                }
                step(task);
            }
        }

        void stopAll()
        {
            {
                std::lock_guard lock(m_mutex);
            }
            m_ready.notify_all();
        }

        unsigned long long steps() const { return m_steps; }

    private:
        void step(const Task& task)
        {
            m_steps += 1;
            std::this_thread::sleep_for(std::chrono::microseconds(500)); // the step's work
            if (task.step < 200)
                push({ task.seed, task.step + 1 }); // the next step: wakes another worker
        }

        std::mutex m_mutex;
        std::condition_variable m_ready;
        std::deque<Task> m_tasks;
        std::atomic<unsigned long long> m_steps{ 0 };
    };

    class Feeder
    {
    public:
        explicit Feeder(Pool& pool) : m_pool(pool) {}

        void run(double busySeconds, const std::atomic<bool>& stop)
        {
            const auto end = std::chrono::steady_clock::now() + std::chrono::duration<double>(busySeconds);
            for (int seed = 0; !stop && std::chrono::steady_clock::now() < end; ++seed)
            {
                m_pool.push({ seed, 0 });
                std::this_thread::sleep_for(std::chrono::seconds(1));
            }
        }

    private:
        Pool& m_pool;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    double busy = 5;
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--busy")
            busy = std::atof(argv[i + 1]);
    std::printf("peers: 4 workers, seeds for %.0f s, %.0f s\n", busy, runtime);

    std::atomic<bool> stop{ false };
    peers::Pool pool;
    peers::Feeder feeder(pool);
    std::vector<std::thread> workers;
    for (int i = 0; i < 4; ++i)
        workers.emplace_back([&] { pool.work(stop); });
    std::thread feederThread([&] { feeder.run(busy, stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    pool.stopAll();
    feederThread.join();
    for (auto& t : workers)
        t.join();
    std::printf("steps: %llu\n", pool.steps());
    return 0;
}
