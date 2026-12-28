// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// deepcatch: a library without hooks catches what the program's function throws, then calls it again deeper on the stack
// (check\deepcatch.check, check\deepcatch.expected). The function also calls itself, so the pair it would make with the call
// that threw is there already.
//   deepcatch [--runtime <seconds>]
//   deepcatch --levels <n>    waits for a line, makes its calls n calls deep, waits for a line

#include "quiet.h"
#include "work_queue.h"

#include <windows.h>

#include <cstdio>
#include <cstdlib>
#include <cstring>

volatile long long g_sink = 0;

#define CC __declspec(noinline)

enum { Once = 0, Throws = 2, ThrowsDeeper = 10 };

CC void cc_work(int value)
{
    g_sink = g_sink + value;
    if (value == Once)
        cc_work(1);
    if (value == Throws)
        throw value;
    if (value == ThrowsDeeper)
        cc_work(Throws);
    g_sink = g_sink + 1;
}

CC void cc_direct_large() { quiet_calls(cc_work, Throws, true); }
CC void cc_direct_small() { quiet_calls(cc_work, Throws, false); }
CC void cc_deeper_large() { quiet_calls(cc_work, ThrowsDeeper, true); }
CC void cc_deeper_small() { quiet_calls(cc_work, ThrowsDeeper, false); }

CC void cc_rounds(int levels)
{
    if (levels > 0)
        return cc_rounds(levels - 1);
    for (int i = 0; i < 50; ++i)
    {
        cc_direct_large();
        cc_direct_small();
        cc_deeper_large();
        cc_deeper_small();
    }
}

int main(int argc, char** argv)
{
    if (argc > 2 && std::strcmp(argv[1], "--levels") == 0)
    {
        std::puts("ready");
        std::fflush(stdout);
        std::getchar();
        cc_rounds(std::atoi(argv[2]));
        std::puts("done");
        std::fflush(stdout);
        std::getchar();
        return 0;
    }
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    cc_rounds(0);
    std::printf("deepcatch: %.0f s, %lld\n", runtime, g_sink);
    std::fflush(stdout);
    Sleep(static_cast<DWORD>(runtime * 1000));
    return 0;
}
