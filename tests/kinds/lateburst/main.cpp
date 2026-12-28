// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// lateburst: a start burst that is not at the program's start. main idles for --delay S seconds (5),
// then starts a thread whose start-up code calls 300 small functions 20,000 times each (12 million
// events in a second or two: a ring holds 65,536), and then sleeps in a loop. The viewer's quick
// muting ran only until its first analysis (the program's first second): a thread started later
// lost most of its start (in a real program 541,453 events of one thread).

#include <windows.h>

#include <array>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <thread>
#include <utility>

namespace lateburst
{
    template <unsigned N>
    __declspec(noinline) double step(double x) { return x * 1.0000001 + N; }

    using Step = double (*)(double);

    template <std::size_t... I>
    std::array<Step, sizeof...(I)> steps(std::index_sequence<I...>) { return { &step<I>... }; }

    class Loader
    {
    public:
        // The start-up code: tables filled by many small functions.
        double load(unsigned rounds)
        {
            static const auto table = steps(std::make_index_sequence<300>());
            double x = 1;
            for (unsigned r = 0; r < rounds; r++)
                for (Step s : table)
                    x = s(x);
            return x;
        }

        void run(double seconds, unsigned rounds)
        {
            auto t0 = std::chrono::steady_clock::now();
            double x = load(rounds);
            auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count();
            std::printf("loaded: %g\n", x);
            std::printf("loaded in %lld ms\n", static_cast<long long>(ms));
            std::fflush(stdout);
            for (int i = 0; i < static_cast<int>(seconds); i++)
                tick();
        }

    private:
        void tick() { Sleep(1000); }
    };

    void idle(double seconds)
    {
        for (int i = 0; i < static_cast<int>(seconds * 10); i++)
            Sleep(100);
    }
}

int main(int argc, char** argv)
{
    double runtime = 60, delay = 5;
    unsigned rounds = 20000;
    for (int i = 1; i + 1 < argc; i++)
    {
        std::string_view a = argv[i];
        if (a == "--runtime")
            runtime = std::atof(argv[++i]);
        else if (a == "--delay")
            delay = std::atof(argv[++i]);
        else if (a == "--rounds")
            rounds = static_cast<unsigned>(std::atoi(argv[++i]));
    }
    lateburst::idle(delay);
    lateburst::Loader loader;
    std::thread worker([&] { loader.run(runtime - delay, rounds); });
    worker.join();
    return 0;
}
