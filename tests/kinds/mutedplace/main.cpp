// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// mutedplace: a hot (muted) function called from two places on one thread: once at the thread's start
// (prepare → step → hot) and all the time in its loop (tick → step → hot). The runtime counts muted calls
// per caller → callee (step → hot), not per place: the count under prepare went on growing with the
// loop's calls, minutes after prepare had returned. It must stay as it was when prepare ended.
// Also greet → step → hot, one call at the very start (hot still recorded then): it showed x31, its
// share of the pair's calls by the few recorded before hot was muted; it is exactly 1.
//   mutedplace [--runtime <seconds>]

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <cstdio>
#include <thread>

namespace mutedplace
{
    volatile int g_sink = 0;

    void hot(int i) { g_sink = g_sink + i; }

    void step(int n)
    {
        for (int i = 0; i < n; ++i)
            hot(i);
    }

    // Once, first: a single call of hot (recorded: not muted yet).
    void greet()
    {
        step(1);
    }

    // Once, at the thread's start.
    void prepare()
    {
        for (int i = 0; i < 200; ++i)
            step(100);
    }

    // In the loop, about 100 times a second.
    void tick()
    {
        for (int i = 0; i < 50; ++i)
            step(100);
    }

    class Worker
    {
    public:
        void run(const std::atomic<bool>& stop)
        {
            greet();
            prepare();
            while (!stop)
            {
                tick();
                Sleep(10);
            }
        }
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    std::printf("mutedplace: %.0f s\n", runtime);
    std::atomic<bool> stop{ false };
    mutedplace::Worker worker;
    std::thread t([&] { worker.run(stop); });
    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    t.join();
    return 0;
}
