// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "../common.h"

#include <stop_token>
#include <thread>

namespace plant::ipc
{
    // What the parent shares with the child process in shared memory.
    struct TelemetryBlock
    {
        unsigned sequence = 0;
        double values[4] = {};
    };

    inline std::wstring pipeName(unsigned long parentPid) { return L"\\\\.\\pipe\\plant_" + std::to_wstring(parentPid); }
    inline std::wstring mailslotName(unsigned long parentPid) { return L"\\\\.\\mailslot\\plant_" + std::to_wstring(parentPid); }

    // Starts this program again as the child process (CreateProcess, "--child <pid>").
    class ChildProcess
    {
    public:
        void spawn();

    private:
        PROCESS_INFORMATION m_info{};
    };

    // Asks the child to calculate over a named pipe: WriteFile the request, ReadFile the answer.
    class RemoteCalc
    {
    public:
        void start() { m_thread = std::jthread([this](std::stop_token stop) { run(stop); }); }

    private:
        void run(std::stop_token stop);
        HANDLE connect(std::stop_token stop);
        double ask(HANDLE pipe, unsigned n);

        std::jthread m_thread;
    };

    // Publishes values to the child in shared memory (CreateFileMapping), under a named mutex,
    // signals a named event, then releases the mutex and waits for the child's acknowledgement (a
    // named semaphore) in one call: SignalObjectAndWait.
    class Telemetry
    {
    public:
        void start() { m_thread = std::jthread([this](std::stop_token stop) { run(stop); }); }

    private:
        void run(std::stop_token stop);
        void publish(TelemetryBlock* block, unsigned sequence);

        std::jthread m_thread;
    };

    // Reads the child's log lines from a mailslot (CreateMailslot, ReadFile).
    class LogCollector
    {
    public:
        void start() { m_thread = std::jthread([this](std::stop_token stop) { run(stop); }); }

    private:
        void run(std::stop_token stop);

        unsigned m_lines = 0;
        std::jthread m_thread;
    };

    namespace child
    {
        // The child process: answers on the pipe, reads the telemetry, writes to the mailslot;
        // ends when the parent ends.
        int childMain();
    }
}
