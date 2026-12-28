// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// manypairs: threads with far more caller -> callee pairs than the runtime's table held before (32,768 per thread;
// Godot's main thread has 110,000 to 195,000). The runtime grows a thread's table and its index on demand.
// - main: 640 callers each call the same 640 leaves (409,600 pairs), then works in a loop (Steady::tick).
// - Big::run: a thread with 200,000 pairs that ends; After::run starts 3 s later and takes its slot (a slot rests 2 s):
//   its table must be its own (the big thread's pairs cleared, its index too).
// - Small::run: a thread with a few pairs all along (a small thread costs as before).
// Prints the slowest single caller (a step of the table or a doubling of the index happens inside one).
//   manypairs [--runtime <seconds>]

#include "work_queue.h"

#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <thread>
#include <utility>

namespace manypairs
{
    constexpr int kCallers = 640, kLeaves = 640;
    std::atomic<unsigned long long> g_sink{ 0 };

    using Fn = void (*)();

    template <int I>
    __declspec(noinline) void leaf()
    {
        g_sink.fetch_add(I + 1, std::memory_order_relaxed);
    }

    template <int... I>
    constexpr auto make_leaves(std::integer_sequence<int, I...>)
    {
        return std::array<Fn, sizeof...(I)>{ &leaf<I>... };
    }
    const auto g_leaves = make_leaves(std::make_integer_sequence<int, kLeaves>{});

    // Each caller is a function of its own: calls from caller<I> to leaf<J> are pair (I, J).
    template <int I>
    __declspec(noinline) void caller(int leaves)
    {
        for (int j = 0; j < leaves; ++j)
            g_leaves[j]();
    }

    using CallerFn = void (*)(int);
    template <int... I>
    constexpr auto make_callers(std::integer_sequence<int, I...>)
    {
        return std::array<CallerFn, sizeof...(I)>{ &caller<I>... };
    }
    const auto g_callers = make_callers(std::make_integer_sequence<int, kCallers>{});

    // Calls callers [0, callers) with all leaves each; the slowest single caller in ms.
    double callAll(int callers, int leaves)
    {
        double slowest = 0;
        for (int i = 0; i < callers; ++i)
        {
            auto t0 = std::chrono::steady_clock::now();
            g_callers[i](leaves);
            slowest = (std::max)(slowest, std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count());
        }
        return slowest;
    }

    struct Steady
    {
        static __declspec(noinline) void tick()
        {
            g_callers[0](8);
            Sleep(20);
        }
    };

    struct Big
    {
        static __declspec(noinline) void run()
        {
            const double slowest = callAll(320, 625); // 200,000 pairs
            std::printf("manypairs: Big::run made 200,000 pairs (slowest caller %.1f ms), ends\n", slowest);
        }
    };

    struct After
    {
        static __declspec(noinline) void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                g_callers[1](4);
                Sleep(30);
            }
        }
    };

    struct Small
    {
        static __declspec(noinline) void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                g_callers[2](3);
                Sleep(25);
            }
        }
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    std::printf("manypairs: %d x %d pairs on main, %.0f s\n", manypairs::kCallers, manypairs::kLeaves, runtime);
    std::atomic<bool> stop{ false };
    std::thread small([&stop] { manypairs::Small::run(stop); });
    std::thread big([] { manypairs::Big::run(); });
    big.join();

    auto t0 = std::chrono::steady_clock::now();
    const double slowest = manypairs::callAll(manypairs::kCallers, manypairs::kLeaves);
    std::printf("manypairs: main made %d pairs in %.0f ms (slowest caller %.1f ms)\n", manypairs::kCallers * manypairs::kLeaves,
        std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count(), slowest);

    Sleep(3000); // Big::run's slot rests 2 s, then After::run takes it
    std::thread after([&stop] { manypairs::After::run(stop); });
    const auto end = std::chrono::steady_clock::now() + std::chrono::duration<double>(runtime);
    while (std::chrono::steady_clock::now() < end)
        manypairs::Steady::tick();
    stop = true;
    after.join();
    small.join();
    std::printf("manypairs: done (%llu)\n", manypairs::g_sink.load());
    return 0;
}
