// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// quietpool: a library without hooks (no ThreadInsight in its project) that calls the program back on the Windows thread
// pool and catches what the program's function throws. The program's calls left that way have no end the hooks see, and no
// function of the program catches them.
#include <windows.h>

#include <stdexcept>

#include "quiet.h"

namespace
{
    struct Watch
    {
        void (*call)(int);
        HANDLE ready;
        int calls;
    };

    // A wait's callback, right below the pool's code. Optimized, as a library is: the call it makes begins higher on the
    // stack than the program's next callback, which so looks like a call made by the one that threw.
#pragma runtime_checks("", off)
#pragma optimize("gt", on)
    void CALLBACK OnReady(PTP_CALLBACK_INSTANCE, PVOID data, PTP_WAIT, TP_WAIT_RESULT)
    {
        Watch& watch = *static_cast<Watch*>(data);
        try
        {
            watch.call(watch.calls++);
        }
        catch (const std::exception&)
        {
        }
    }
#pragma optimize("", on)
#pragma runtime_checks("", restore)
}

void quiet_calls(int times, void (*call)(int), void (*after)(int), PTP_CALLBACK_ENVIRON pool)
{
    Watch watch{ call, CreateEventW(nullptr, FALSE, FALSE, nullptr), 0 };
    PTP_WAIT wait = CreateThreadpoolWait(OnReady, &watch, pool);
    for (int i = 0; i < times; ++i)
    {
        SetThreadpoolWait(wait, watch.ready, nullptr);
        SetEvent(watch.ready);
        while (WaitForSingleObject(watch.ready, 0) == WAIT_OBJECT_0) // not taken by the pool yet
        {
            SetEvent(watch.ready);
            Sleep(0);
        }
        WaitForThreadpoolWaitCallbacks(wait, FALSE);
        after(i);
    }
    CloseThreadpoolWait(wait);
    CloseHandle(watch.ready);
}
