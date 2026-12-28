// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// quickdll: a dll with a static C runtime (/MT): QD_Start starts its poll thread,
// QD_Call hands it a job and waits for the answer, QD_Stop is not called by the test (the thread
// runs until the process ends).

#include <windows.h>

#include <process.h>

namespace quickdll
{
    HANDLE g_job = nullptr, g_done = nullptr, g_thread = nullptr;
    volatile bool g_stop = false;

    class Poller
    {
    public:
        void run()
        {
            while (!g_stop)
                if (WaitForSingleObject(g_job, 20) == WAIT_OBJECT_0)
                    answer();
        }

    private:
        void answer() { SetEvent(g_done); }
    };

    Poller g_poller;

    unsigned __stdcall PollThread(void*)
    {
        g_poller.run();
        return 0;
    }
}

extern "C" __declspec(dllexport) void QD_Start()
{
    quickdll::g_job = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    quickdll::g_done = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    // _beginthreadex of the dll's own (static) C runtime.
    quickdll::g_thread = reinterpret_cast<HANDLE>(_beginthreadex(nullptr, 0, quickdll::PollThread, nullptr, 0, nullptr));
}

// Stops the poll thread and waits until it has ended.
extern "C" __declspec(dllexport) void QD_Stop()
{
    quickdll::g_stop = true;
    WaitForSingleObject(quickdll::g_thread, INFINITE);
    CloseHandle(quickdll::g_thread);
}

extern "C" __declspec(dllexport) int QD_Call()
{
    SetEvent(quickdll::g_job);
    return WaitForSingleObject(quickdll::g_done, 1000) == WAIT_OBJECT_0;
}
