// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// burst: many threads at once, that end and come again. Each round starts --threads N threads (50)
// at the same time, they work for --seconds S (10) and end, then the next round starts after 1 s;
// --rounds R (5) rounds, by turns Worker::run and Sampler::run threads. Each thread has a
// thread_local log whose destructor runs (own code, hooked) while the thread ends: after the Live
// View runtime was told the thread ends.

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <thread>
#include <vector>

namespace burst
{
    std::atomic<unsigned long long> g_flushed{ 0 };

    // A per-thread log, flushed when its thread ends.
    class ThreadLog
    {
    public:
        void add(double value) { m_sum += value; ++m_count; }
        ~ThreadLog() { flush(); }

    private:
        void flush() { g_flushed += m_count; }

        double m_sum = 0;
        unsigned m_count = 0;
    };

    thread_local ThreadLog t_log;

    double compute(unsigned id, unsigned step)
    {
        double x = 0;
        for (unsigned i = 0; i < 200; ++i)
            x += std::sin(id * 0.1 + step * 0.01 + i);
        return x;
    }

    class Worker
    {
    public:
        void run(unsigned id, double seconds)
        {
            auto end = std::chrono::steady_clock::now() + std::chrono::duration<double>(seconds);
            for (unsigned step = 0; std::chrono::steady_clock::now() < end; ++step)
            {
                t_log.add(compute(id, step));
                std::this_thread::sleep_for(std::chrono::milliseconds(20));
            }
        }
    };

    class Sampler
    {
    public:
        void run(unsigned id, double seconds)
        {
            auto end = std::chrono::steady_clock::now() + std::chrono::duration<double>(seconds);
            for (unsigned step = 0; std::chrono::steady_clock::now() < end; ++step)
            {
                t_log.add(sample(id, step));
                std::this_thread::sleep_for(std::chrono::milliseconds(30));
            }
        }

    private:
        double sample(unsigned id, unsigned step) { return compute(id + 1000, step) * 0.5; }
    };

    void round(unsigned number, unsigned threads, double seconds)
    {
        std::vector<std::thread> running;
        for (unsigned i = 0; i < threads; ++i)
            if (number % 2 == 0)
                running.emplace_back([i, seconds] { Worker().run(i, seconds); });
            else
                running.emplace_back([i, seconds] { Sampler().run(i, seconds); });
        for (auto& t : running)
            t.join();
    }
}

int main(int argc, char** argv)
{
    unsigned threads = 50, rounds = 5;
    double seconds = 10;
    for (int i = 1; i + 1 < argc; ++i)
    {
        std::string_view a = argv[i];
        if (a == "--threads")
            threads = static_cast<unsigned>(std::atoi(argv[++i]));
        else if (a == "--seconds")
            seconds = std::atof(argv[++i]);
        else if (a == "--rounds")
            rounds = static_cast<unsigned>(std::atoi(argv[++i]));
    }
    std::printf("burst: %u rounds of %u threads for %.0f s\n", rounds, threads, seconds);
    for (unsigned r = 0; r < rounds; ++r)
    {
        std::printf("round %u: %s\n", r + 1, r % 2 == 0 ? "Worker::run" : "Sampler::run");
        std::fflush(stdout);
        burst::round(r, threads, seconds);
        std::this_thread::sleep_for(std::chrono::seconds(1));
    }
    std::printf("flushed %llu\n", burst::g_flushed.load());
    return 0;
}
