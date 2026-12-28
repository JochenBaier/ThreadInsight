// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// endcounts: 20 short threads, one every 250 ms, each calls tick() exactly 100,000 times (hot: muted)
// and ends. tick's calls come from the runtime's pair counts: all 2,000,000 of them. The viewer kept an
// ended thread's counts as of its last analysis (it missed its last calls), and none of a thread that
// lived between two analyses.
//   endcounts [--runtime <seconds>]

#include "work_queue.h"

#include <chrono>
#include <cstdio>
#include <thread>

namespace endcounts
{
    volatile unsigned long long g_sum = 0;

    void tick(int i) { g_sum = g_sum + static_cast<unsigned>(i); }

    void burst()
    {
        for (int i = 0; i < 100000; ++i)
            tick(i);
    }
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    std::printf("endcounts: 20 threads of 100,000 calls, %.0f s\n", runtime);
    for (int t = 0; t < 20; ++t)
    {
        std::thread(endcounts::burst).join();
        std::this_thread::sleep_for(std::chrono::milliseconds(250));
    }
    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    std::printf("sum: %llu\n", endcounts::g_sum);
    return 0;
}
