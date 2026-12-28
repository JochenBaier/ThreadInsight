// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// fulltree: one function that calls more different functions than a call tree node may have (5,000): Scanner::scanAll
// calls 5,010 instances of a template, one after the other, every second. The last 10 have no row: the box says "tree
// full", and they are not counted as calls of scanAll (it showed one call per update as 11).
//   fulltree [--runtime <seconds>]

#include "work_queue.h"

#include <array>
#include <chrono>
#include <cstdio>
#include <thread>
#include <utility>

namespace fulltree
{
    volatile unsigned g_sum = 0;

    template <int N>
    __declspec(noinline) void probe()
    {
        g_sum = g_sum + N;
    }

    template <int... N>
    constexpr auto table(std::integer_sequence<int, N...>)
    {
        return std::array<void (*)(), sizeof...(N)>{ &probe<N>... };
    }
    // All 5,010 called from scanAll itself (through a table: one function, not thousands of calls written out).
    constexpr auto g_probes = table(std::make_integer_sequence<int, 5010>{});

    class Scanner
    {
    public:
        void scanAll()
        {
            for (auto probeOne : g_probes)
                probeOne();
        }
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    std::printf("fulltree: 5,010 different calls in one call, every second, %.0f s\n", runtime);
    auto end = std::chrono::steady_clock::now() + std::chrono::duration<double>(runtime);
    fulltree::Scanner scanner;
    while (std::chrono::steady_clock::now() < end)
    {
        scanner.scanAll();
        std::this_thread::sleep_for(std::chrono::seconds(1));
    }
    return 0;
}
