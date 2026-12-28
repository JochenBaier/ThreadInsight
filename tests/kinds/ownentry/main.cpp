// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// ownentry: a program with its own entry point (entry.c, like Godot's ShimMainCRTStartup) and a library thread whose
// work has lambdas deep inside (third_party/shapelib, like thorvg's SVG loader on its task thread). The main thread
// must be named main, not after the entry; the library thread not after a function below a lambda deep in its work.
#include "shapes.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <string>
#include <thread>

// A namespace's function named main, run by a thread of the program's own (not the program's main).
namespace worker
{
    std::atomic<bool> g_stop{false};

    int main()
    {
        while (!g_stop)
            Sleep(40);
        return 0;
    }
}

namespace ownentry
{
    DWORD WINAPI WorkerEntry(void*)
    {
        return DWORD(worker::main());
    }

    void Tick()
    {
        Sleep(50);
    }
}

int main(int argc, char** argv)
{
    int seconds = 10;
    for (int i = 1; i + 1 < argc; i++)
        if (std::string(argv[i]) == "--runtime")
            seconds = std::atoi(argv[i + 1]);
    shapelib::Loader loader;
    // Straight into the library (no lambda of the program's): the thread runs only library code.
    std::thread worker(&shapelib::Loader::Run, &loader);
    std::thread flusher = loader.StartFlusher();
    HANDLE own = CreateThread(nullptr, 0, ownentry::WorkerEntry, nullptr, 0, nullptr);
    auto end = std::chrono::steady_clock::now() + std::chrono::seconds(seconds);
    while (std::chrono::steady_clock::now() < end)
        ownentry::Tick();
    loader.Stop();
    worker.join();
    flusher.join();
    worker::g_stop = true;
    WaitForSingleObject(own, INFINITE);
    CloseHandle(own);
    std::printf("ownentry done\n");
    return 0;
}
