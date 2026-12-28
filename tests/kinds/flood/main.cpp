// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// flood: more call events than the viewer can process, none of them from a function called often
// enough to be muted (as a Debug build with many template instances): 3 threads, each calling 600
// different functions 500 times a second (900,000 calls, 1.8 million events a second; each function
// 1,500 times a second in all, under the 2,000 at which the viewer mutes a function).
// The viewer must stay responsive and keep up with what it shows (the rest is counted as lost).
//   --runtime S  seconds to run (default 3600)

#include "work_queue.h"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <thread>
#include <utility>
#include <vector>

namespace flood
{
    std::atomic<long long> g_sink{ 0 };

    template <int N>
    struct Step
    {
        static int Run(int x) { return x * 31 + N; }
    };

    template <int... N>
    int RunAll(int x, std::integer_sequence<int, N...>)
    {
        int sum = 0;
        ((sum += Step<N>::Run(x)), ...);
        return sum;
    }

    // One tick: each of the 600 functions once.
    int Tick(int x)
    {
        return RunAll(x, std::make_integer_sequence<int, 600>{});
    }

    class Flooder
    {
    public:
        void run(const std::atomic<bool>& stop)
        {
            auto next = std::chrono::steady_clock::now();
            for (int x = 0; !stop; ++x)
            {
                g_sink += Tick(x);
                next += std::chrono::milliseconds(2);
                // Not sleep_until: Windows' timer (15.6 ms) would make a tick of 2 ms one of 15 ms.
                while (std::chrono::steady_clock::now() < next)
                    std::this_thread::yield();
            }
        }
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    std::printf("flood: %.0f s, 3 threads x 600 functions x 500/s\n", runtime);
    std::atomic<bool> stop{ false };
    std::vector<flood::Flooder> flooders(3);
    std::vector<std::thread> threads;
    for (auto& f : flooders)
        threads.emplace_back([&f, &stop] { f.run(stop); });
    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    for (auto& t : threads)
        t.join();
    return 0;
}
