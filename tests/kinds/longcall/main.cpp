// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// longcall: one long CPU-bound call. After a short warm-up, main calls crunch() for --crunch seconds
// (default 50) of pure computation (no hooked call inside). While it runs it is busy: the viewer
// showed no busy time for it until it returned (only calls that ended counted). Also a thread that
// never runs hooked code (it starts in the OS's Sleep, named "Idle"): it was on no page. And a thread
// that leaves with ExitThread from inside leaveEarly (its frame never returns): it is not busy after
// its end (its open frame went on getting busy time).
//   longcall [--crunch <seconds>] [--runtime <seconds>]

#include "work_queue.h"

#include <windows.h>

#include <cstdio>
#include <string_view>

namespace longcall
{
    volatile double g_sink = 0;

    void leaveEarly()
    {
        Sleep(500);
        ExitThread(0); // the frames above do not return
    }

    DWORD WINAPI quitter(void*)
    {
        leaveEarly();
        return 0;
    }

    void warmUp()
    {
        Sleep(1000);
    }

    // Computes for `seconds` (the clock read from the OS, not through a hooked call).
    void crunch(double seconds)
    {
        const ULONGLONG end = GetTickCount64() + static_cast<ULONGLONG>(seconds * 1000);
        double x = 1;
        while (GetTickCount64() < end)
            for (int i = 0; i < 100000; ++i)
                x = x * 1.0000001 + 0.0000001;
        g_sink = x;
    }
}

int main(int argc, char** argv)
{
    double crunch = 50;
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--crunch")
            crunch = std::atof(argv[i + 1]);
    std::printf("longcall: crunch for %.0f s\n", crunch);
    // Sleep(INFINITE) as the thread function: no hooked call, ever.
    HANDLE idle = CreateThread(nullptr, 0, reinterpret_cast<LPTHREAD_START_ROUTINE>(&Sleep), reinterpret_cast<void*>(static_cast<ULONG_PTR>(INFINITE)), 0, nullptr);
    SetThreadDescription(idle, L"Idle");
    CloseHandle(idle);
    CloseHandle(CreateThread(nullptr, 0, longcall::quitter, nullptr, 0, nullptr));
    longcall::warmUp();
    longcall::crunch(crunch);
    std::printf("done: %f\n", longcall::g_sink);
    return 0;
}
