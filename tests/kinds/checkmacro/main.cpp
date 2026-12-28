// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// checkmacro: a macro at the start of each function calls a tiny inline function (isRunning, an interlocked read): called
// 100,000s of times a second, so it is counted only, not recorded. Its row belongs at its place in the box: first in
// Station::measure, which connects, reads and closes after it, first in Station::connect too. It was the last row of a
// function that calls it only after it was muted.
//   checkmacro [--runtime <seconds>]

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <cstdio>
#include <thread>

namespace checkmacro
{
    volatile long g_running = 1;
    volatile int g_sink = 0;

    inline bool isRunning() { return InterlockedExchangeAdd(&g_running, 0) == 1; }
}
#define CHECK_RUNNING() if (!checkmacro::isRunning()) return

namespace checkmacro
{
    void sample(int i)
    {
        CHECK_RUNNING();
        g_sink = g_sink + i;
    }

    // Busy all the time: isRunning is muted soon.
    void sampling(const std::atomic<bool>& stop)
    {
        while (!stop)
        {
            for (int i = 0; i < 2000; ++i)
                sample(i);
            Sleep(10);
        }
    }

    class Station
    {
    public:
        void run(const std::atomic<bool>& stop)
        {
            Sleep(3000); // isRunning is muted by now
            for (int i = 0; !stop; ++i)
            {
                measure(i % 10 == 0);
                Sleep(100);
            }
        }

    private:
        void measure(bool connectAgain)
        {
            CHECK_RUNNING();
            if (connectAgain)
                connect();
            read();
            close();
        }

        void connect()
        {
            CHECK_RUNNING();
            Sleep(5);
        }

        void read() { Sleep(10); }
        void close() { Sleep(1); }
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    std::printf("checkmacro: %.0f s\n", runtime);
    std::atomic<bool> stop{ false };
    checkmacro::Station station;
    std::thread busy([&] { checkmacro::sampling(stop); });
    std::thread t([&] { station.run(stop); });
    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    t.join();
    busy.join();
    return 0;
}
