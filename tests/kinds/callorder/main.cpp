// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// callorder: every count and every place in the order of the calls known from the source, checked together
// (check\callorder.check, check\callorder.expected: "exactorder").
//   cc_visit_thread  12 visits: cc_connect, cc_read x20, cc_close; cc_login only in the 4th (between connect and read),
//                    cc_backup only in the 7th (between read and close), cc_farewell after the last
//   cc_check_thread  cc_enabled is a tiny check every function makes first (by a macro), counted only, not recorded; from
//                    the 3rd s on, 200 rounds: cc_measure > cc_enabled, cc_open (every 10th), cc_sample, cc_shut;
//                    cc_open > cc_enabled, cc_tune
//   cc_busy_thread   makes cc_enabled a function called very often: 400 times 5,000 calls
//   cc_branch_thread 1,000 times cc_choose: every other time cc_left, else cc_right; cc_both after either; cc_rare after
//                    cc_both in the 500th
//   callorder [--runtime <seconds>]

#include "work_queue.h"

#include <windows.h>

#include <cstdio>
#include <thread>
#include <vector>

thread_local volatile long long g_sink = 0;
volatile long g_on = 1;
HANDLE g_done; // set at the end: the threads wait for it, their counts stay

#define CC __declspec(noinline)

// ---- a session, again and again
CC void cc_connect() { g_sink = g_sink + 1; }
CC void cc_login() { g_sink = g_sink + 2; }
CC void cc_read() { g_sink = g_sink + 3; }
CC void cc_backup() { g_sink = g_sink + 4; }
CC void cc_close() { g_sink = g_sink + 5; }
CC void cc_farewell() { g_sink = g_sink + 6; }

CC void cc_visit(int visit)
{
    cc_connect();
    if (visit == 3)
        cc_login();
    for (int i = 0; i < 20; ++i)
        cc_read();
    if (visit == 6)
        cc_backup();
    cc_close();
}

void cc_visit_thread()
{
    for (int visit = 0; visit < 12; ++visit)
    {
        cc_visit(visit);
        Sleep(200); // over several updates: rows that came later must find their place
    }
    cc_farewell();
    WaitForSingleObject(g_done, INFINITE);
}

// ---- a check called first everywhere, too often to be recorded
CC bool cc_enabled() { return InterlockedExchangeAdd(&g_on, 0) == 1; }
#define CHECK_ENABLED() if (!cc_enabled()) return

CC void cc_tick() { CHECK_ENABLED(); }
void cc_busy_thread()
{
    for (int i = 0; i < 400; ++i)
    {
        for (int k = 0; k < 5000; ++k)
            cc_tick();
        Sleep(5);
    }
    WaitForSingleObject(g_done, INFINITE);
}

CC void cc_tune() { g_sink = g_sink + 1; }
CC void cc_open()
{
    CHECK_ENABLED();
    cc_tune();
}
CC void cc_sample() { g_sink = g_sink + 2; }
CC void cc_shut() { g_sink = g_sink + 3; }
CC void cc_measure(int round)
{
    CHECK_ENABLED();
    if (round % 10 == 0)
        cc_open();
    cc_sample();
    cc_shut();
}
void cc_check_thread()
{
    Sleep(3000); // cc_enabled is not recorded any more by now
    for (int round = 0; round < 200; ++round)
    {
        cc_measure(round);
        Sleep(10);
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- one or the other
CC void cc_left() { g_sink = g_sink + 1; }
CC void cc_right() { g_sink = g_sink + 2; }
CC void cc_both() { g_sink = g_sink + 3; }
CC void cc_rare() { g_sink = g_sink + 4; }
CC void cc_choose(int i)
{
    if (i % 2 == 0)
        cc_left();
    else
        cc_right();
    cc_both();
    if (i == 499)
        cc_rare();
}
void cc_branch_thread()
{
    for (int i = 0; i < 1000; ++i)
    {
        cc_choose(i);
        if (i % 100 == 99)
            Sleep(300);
    }
    WaitForSingleObject(g_done, INFINITE);
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    std::printf("callorder: %.0f s\n", runtime);
    g_done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    std::vector<std::thread> threads;
    threads.emplace_back(cc_visit_thread);
    threads.emplace_back(cc_check_thread);
    threads.emplace_back(cc_busy_thread);
    threads.emplace_back(cc_branch_thread);
    Sleep(static_cast<DWORD>(runtime * 1000));
    SetEvent(g_done);
    for (auto& t : threads)
        t.join();
    std::printf("done\n");
    return 0;
}
