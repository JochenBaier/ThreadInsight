// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// poolcatch: exceptions that leave the program's functions into a library without hooks, on a thread of the Windows
// thread pool that goes on with the program's work items (check\poolcatch.check, check\poolcatch.expected).
//   quiet_calls (quiet.cpp, no hooks)   400 times: cc_fetch > cc_parse on the pool's only thread, every other one throws
//                                       and the library catches it; after each, a work item: cc_item > cc_store
//   poolcatch [--runtime <seconds>]

#include "quiet.h"
#include "work_queue.h"

#include <windows.h>

#include <cstdio>
#include <stdexcept>

volatile long long g_sink = 0;

#define CC __declspec(noinline)

CC void cc_parse(int i)
{
    g_sink = g_sink + i;
    if (i % 2 == 0)
        throw std::runtime_error("not a number");
}
CC void cc_fetch(int i)
{
    cc_parse(i);
    g_sink = g_sink + 1;
}

CC void cc_store() { g_sink = g_sink + 2; }
CC void CALLBACK cc_item(PTP_CALLBACK_INSTANCE, PVOID, PTP_WORK) { cc_store(); }

PTP_WORK g_work;
CC void cc_submit(int)
{
    SubmitThreadpoolWork(g_work);
    WaitForThreadpoolWorkCallbacks(g_work, FALSE);
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    std::printf("poolcatch: %.0f s\n", runtime);
    PTP_POOL pool = CreateThreadpool(nullptr);
    SetThreadpoolThreadMaximum(pool, 1);
    SetThreadpoolThreadMinimum(pool, 1);
    TP_CALLBACK_ENVIRON environment;
    InitializeThreadpoolEnvironment(&environment);
    SetThreadpoolCallbackPool(&environment, pool);
    g_work = CreateThreadpoolWork(cc_item, nullptr, &environment);
    quiet_calls(400, cc_fetch, cc_submit, &environment);
    std::printf("done, %lld\n", g_sink);
    std::fflush(stdout);
    Sleep(static_cast<DWORD>(runtime * 1000));
    CloseThreadpoolWork(g_work);
    CloseThreadpool(pool);
    return 0;
}
