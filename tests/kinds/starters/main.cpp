// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// starters: threads that start another one and end, while the started one runs on, as a program that sets up its parts in
// threads of their own. Three Setup threads, a second apart; each starts a Station thread and ends 1.5 s later. The main
// thread sleeps until the end. With --short: request threads one after the other, each starts a reply thread and ends 150 ms
// later; the reply takes 1.5 s.

#include "work_queue.h"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <string_view>
#include <thread>
#include <vector>

namespace parts
{
    std::atomic<bool> g_stop{ false };
    std::atomic<int> g_polls{ 0 };

    void poll() { ++g_polls; }

    class Station
    {
    public:
        void run()
        {
            while (!g_stop)
            {
                poll();
                std::this_thread::sleep_for(std::chrono::milliseconds(50));
            }
        }
    };

    class Setup
    {
    public:
        void run()
        {
            prepare();
            m_station = std::thread([] { Station().run(); });
            for (int i = 0; i < 15; ++i)
                prepare();
        }
        void join() { m_station.join(); }

    private:
        void prepare() { std::this_thread::sleep_for(std::chrono::milliseconds(100)); }

        std::thread m_station;
    };

    std::atomic<int> g_replies{ 0 };

    void reply()
    {
        for (int i = 0; i < 15; ++i)
        {
            poll();
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
        --g_replies;
    }

    void request()
    {
        poll();
        ++g_replies;
        std::thread(reply).detach();
        std::this_thread::sleep_for(std::chrono::milliseconds(150));
    }

    void serve(double seconds)
    {
        const auto end = std::chrono::steady_clock::now() + std::chrono::duration<double>(seconds);
        while (std::chrono::steady_clock::now() < end)
        {
            std::thread(request).join();
        }
        while (g_replies > 0)
            std::this_thread::sleep_for(std::chrono::milliseconds(20));
    }
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    for (int i = 1; i < argc; ++i)
        if (std::string_view(argv[i]) == "--short")
        {
            parts::serve(runtime);
            return 0;
        }
    parts::Setup setups[3];
    std::vector<std::thread> threads;
    for (auto& setup : setups)
    {
        threads.emplace_back([&setup] { setup.run(); });
        std::this_thread::sleep_for(std::chrono::seconds(1));
    }
    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    parts::g_stop = true;
    for (auto& thread : threads)
        thread.join();
    for (auto& setup : setups)
        setup.join();
    std::printf("starters: %d polls\n", parts::g_polls.load());
    return 0;
}
