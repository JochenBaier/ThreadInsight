// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// fibers: a thread that runs its work on fibers (stacks of their own) and switches between them in the middle of calls, some
// of them deleted while others go on; and calls left by an exception on them. Every call is counted once
// (check\fibers.check); below which call it is shown can be another fiber's.
//   cc_schedule   200 rounds: a new fiber (cc_task > cc_step ×3, a switch back after each, the second one inside cc_step),
//                 beside a fiber that stays (cc_steady > cc_tick, a switch back after each); in every other task cc_fail
//                 throws, caught in cc_task; the task's fiber deleted at its end
//   fibers [--runtime <seconds>]

#include "work_queue.h"

#include <windows.h>

#include <cstdio>
#include <stdexcept>

#define CC __declspec(noinline)

volatile long long g_sink = 0;
void* g_scheduler;

CC void cc_fail()
{
    g_sink = g_sink + 1;
    throw std::runtime_error("failed");
}
CC void cc_step(int i)
{
    g_sink = g_sink + i;
    if (i == 1)
        SwitchToFiber(g_scheduler); // in the middle of a call
}
CC void cc_work(int number)
{
    for (int i = 0; i < 3; ++i)
    {
        cc_step(i);
        SwitchToFiber(g_scheduler);
    }
    if (number % 2 == 0)
    {
        try
        {
            cc_fail();
        }
        catch (const std::exception&)
        {
        }
    }
}

struct Task
{
    int number;
    bool done;
};
void CALLBACK cc_task(void* data)
{
    Task& task = *static_cast<Task*>(data);
    cc_work(task.number);
    task.done = true;
    SwitchToFiber(g_scheduler); // not back: deleted
}

CC void cc_tick() { g_sink = g_sink + 2; }
void CALLBACK cc_steady(void*)
{
    for (;;)
    {
        cc_tick();
        SwitchToFiber(g_scheduler);
    }
}

CC void cc_schedule(void* steady)
{
    for (int i = 0; i < 200; ++i)
    {
        Task task{ i, false };
        void* fiber = CreateFiber(0, cc_task, &task);
        while (!task.done)
        {
            SwitchToFiber(fiber);
            SwitchToFiber(steady);
        }
        DeleteFiber(fiber);
    }
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    std::printf("fibers: %.0f s\n", runtime);
    g_scheduler = ConvertThreadToFiber(nullptr);
    void* steady = CreateFiber(0, cc_steady, nullptr);
    cc_schedule(steady);
    DeleteFiber(steady);
    std::printf("done, %lld\n", g_sink);
    std::fflush(stdout);
    Sleep(static_cast<DWORD>(runtime * 1000));
    return 0;
}
