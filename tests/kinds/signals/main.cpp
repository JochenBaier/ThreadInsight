// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// signals: signals made so often that their events would push all others out of the rings (a tight loop of notify_one
// lost 60 million events, its row showed 9.9 million of 71 million calls). The runtime mutes such a signal:
// every call is counted, no event is lost, and the threads that hand work to each other keep who woke whom.
//   cc_notifier: 5,000,000 x cc_notify, a condition variable nobody waits on
//   cc_setter:   2,000,000 x cc_set, an event a thread waits on (it wakes as often as it can)
//   cc_ping, cc_pong: 1,000 turns with a semaphore each, a tick apart: calm signals
//   --runtime S  seconds to run (default 3600)

#include "work_queue.h"

#include <windows.h>

#include <cstdio>
#include <thread>

namespace
{
    CONDITION_VARIABLE g_nobody = CONDITION_VARIABLE_INIT;
    HANDLE g_often, g_ping, g_pong;
    volatile bool g_stop;

    void cc_notify() { WakeConditionVariable(&g_nobody); }
    void cc_set() { SetEvent(g_often); }

    void cc_notifier()
    {
        for (int i = 0; i < 5'000'000; ++i)
            cc_notify();
        Sleep(INFINITE);
    }

    void cc_setter()
    {
        for (int i = 0; i < 2'000'000; ++i)
            cc_set();
        Sleep(INFINITE);
    }

    void often_waiter()
    {
        while (!g_stop)
            WaitForSingleObject(g_often, INFINITE);
    }

    void cc_give(HANDLE to) { ReleaseSemaphore(to, 1, nullptr); }
    void cc_take(HANDLE from) { WaitForSingleObject(from, INFINITE); }

    void cc_ping()
    {
        for (int i = 0; i < 1'000; ++i)
        {
            Sleep(1);
            cc_give(g_ping);
            cc_take(g_pong);
        }
        Sleep(INFINITE);
    }

    void cc_pong()
    {
        for (int i = 0; i < 1'000; ++i)
        {
            cc_take(g_ping);
            cc_give(g_pong);
        }
        Sleep(INFINITE);
    }
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    g_often = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    g_ping = CreateSemaphoreW(nullptr, 0, 1, nullptr);
    g_pong = CreateSemaphoreW(nullptr, 0, 1, nullptr);
    for (auto run : { cc_notifier, cc_setter, often_waiter, cc_ping, cc_pong })
        std::thread(run).detach();
    Sleep(static_cast<DWORD>(runtime * 1000));
    ExitProcess(0);
}
