// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// wideburst: a start burst the muting cannot stop. main's start-up code calls 4,096 different small
// functions in turn (--rounds times; 400: 3.3 million calls, 6.6 million events), so no function is
// called often in any window: the runtime's own burst muting (64 calls of one function in 30-70 ms)
// and the viewer's (hot functions) find nothing to mute. As a large program's start (Godot's editor:
// theme, fonts, icons). --late S: the same burst S seconds after the start (after the start hold).
// --work N: N iterations of work in each function (no function called often even over a second).
// Then main sleeps until --runtime.

#include <windows.h>

#include <array>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <utility>

namespace wideburst
{
    // Work inside each function (no calls): --work N iterations, so that no function is called 64 times in
    // a window of 30-70 ms either (4,096 functions in turn, each about 0.01 ms with --work 40).
    volatile unsigned g_work = 0;

    template <unsigned A, unsigned B>
    __declspec(noinline) double step(double x)
    {
        for (unsigned i = 0; i < g_work; i++)
            x = x * 0.9999999 + 1e-9;
        return x * 1.0000001 + A + B * 0.5;
    }

    using Step = double (*)(double);

    template <unsigned A, std::size_t... B>
    constexpr std::array<Step, sizeof...(B)> row(std::index_sequence<B...>) { return { &step<A, B>... }; }

    template <std::size_t... A>
    constexpr std::array<std::array<Step, 64>, sizeof...(A)> table(std::index_sequence<A...>)
    {
        return { row<A>(std::make_index_sequence<64>())... };
    }

    class Loader
    {
    public:
        __declspec(noinline) double load(unsigned rounds)
        {
            static const auto steps = table(std::make_index_sequence<64>());
            double x = 1;
            for (unsigned r = 0; r < rounds; r++)
                for (const auto& line : steps)
                    x = part(line, x);
            return x;
        }

    private:
        __declspec(noinline) static double part(const std::array<Step, 64>& line, double x)
        {
            for (Step s : line)
                x = s(x);
            return x;
        }
    };

    void burst(unsigned rounds)
    {
        auto t0 = std::chrono::steady_clock::now();
        Loader loader;
        double x = loader.load(rounds);
        auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count();
        std::printf("loaded: %g in %lld ms\n", x, static_cast<long long>(ms));
        std::fflush(stdout);
    }
}

int main(int argc, char** argv)
{
    double runtime = 30, late = 0;
    unsigned rounds = 400;
    for (int i = 1; i + 1 < argc; i++)
    {
        std::string_view a = argv[i];
        if (a == "--runtime")
            runtime = std::atof(argv[++i]);
        else if (a == "--late")
            late = std::atof(argv[++i]);
        else if (a == "--rounds")
            rounds = static_cast<unsigned>(std::atoi(argv[++i]));
        else if (a == "--work")
            wideburst::g_work = static_cast<unsigned>(std::atoi(argv[++i]));
    }
    auto start = std::chrono::steady_clock::now();
    if (late > 0)
        Sleep(static_cast<DWORD>(late * 1000));
    wideburst::burst(rounds);
    while (std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count() < runtime)
        Sleep(100);
    return 0;
}
