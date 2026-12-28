// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// exceptions, the part compiled as most C++17 programs are (/std:c++17 /Zc:lambda-, CMakeLists.txt): a lambda's name does not
// say there which function it is in. The catch blocks and the lambda are named by their lines: a line added above them
// changes check\exceptions.expected.

#include <windows.h>

#include <thread>

#define CC __declspec(noinline)

extern HANDLE g_done;
extern thread_local volatile long long g_sink;

CC void cc_whole() { g_sink = g_sink + 1; }
CC void cc_half() { g_sink = g_sink + 2; }

// Two catch blocks in one function: told apart by their lines.
CC void cc_two_ways(int i)
{
    try
    {
        if (i % 4 == 0)
            throw 1;
        throw 0.5;
    }
    catch (int)
    {
        cc_whole();
    }
    catch (double)
    {
        cc_half();
    }
}

void cc_two_thread()
{
    for (int i = 0; i < 200; ++i)
        cc_two_ways(i);
    WaitForSingleObject(g_done, INFINITE);
}

// A thread's lambda that throws and catches itself.
std::thread cc_start_old()
{
    return std::thread([] {
        for (int i = 0; i < 200; ++i)
        {
            try
            {
                throw i;
            }
            catch (int)
            {
                cc_whole();
            }
        }
        WaitForSingleObject(g_done, INFINITE);
    });
}
