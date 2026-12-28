// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "remote.h"

#include <chrono>
#include <cstdio>

namespace plant::ipc
{
    void ChildProcess::spawn()
    {
        wchar_t exe[MAX_PATH];
        GetModuleFileNameW(nullptr, exe, MAX_PATH);
        wchar_t args[512];
        swprintf_s(args, L"\"%s\" --child %lu --runtime %.0f --child-stall-after %.1f", exe, GetCurrentProcessId(),
            g_options.runtime + 5, g_options.childStallAfter);
        STARTUPINFOW startup{ sizeof(startup) };
        if (!CreateProcessW(exe, args, nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &startup, &m_info))
            std::printf("plant: could not start the child process (%lu)\n", GetLastError());
    }

    void RemoteCalc::run(std::stop_token stop)
    {
        HANDLE pipe = connect(stop);
        for (unsigned n = 0; pipe != INVALID_HANDLE_VALUE && !stop.stop_requested(); ++n)
        {
            ask(pipe, n);
            std::this_thread::sleep_for(std::chrono::milliseconds(30));
        }
    }

    HANDLE RemoteCalc::connect(std::stop_token stop)
    {
        auto name = pipeName(GetCurrentProcessId());
        while (!stop.stop_requested())
        {
            if (WaitNamedPipeW(name.c_str(), 1000))
            {
                HANDLE pipe = CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
                if (pipe != INVALID_HANDLE_VALUE)
                {
                    DWORD mode = PIPE_READMODE_MESSAGE;
                    SetNamedPipeHandleState(pipe, &mode, nullptr, nullptr);
                    return pipe;
                }
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
        return INVALID_HANDLE_VALUE;
    }

    double RemoteCalc::ask(HANDLE pipe, unsigned n)
    {
        double request[2] = { static_cast<double>(n), 0.5 }, answer = 0;
        DWORD done = 0;
        WriteFile(pipe, request, sizeof(request), &done, nullptr);
        ReadFile(pipe, &answer, sizeof(answer), &done, nullptr); // waits for the child's answer
        return answer;
    }

    void Telemetry::run(std::stop_token stop)
    {
        DWORD pid = GetCurrentProcessId();
        HANDLE mapping = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0, sizeof(TelemetryBlock), objectName(L"telemetry", pid).c_str());
        auto* block = static_cast<TelemetryBlock*>(MapViewOfFile(mapping, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(TelemetryBlock)));
        HANDLE mutex = CreateMutexW(nullptr, FALSE, objectName(L"telemetry_mutex", pid).c_str());
        HANDLE fresh = CreateEventW(nullptr, FALSE, FALSE, objectName(L"telemetry_new", pid).c_str());
        HANDLE ack = CreateSemaphoreW(nullptr, 0, 100, objectName(L"telemetry_ack", pid).c_str());
        for (unsigned sequence = 1; !stop.stop_requested(); ++sequence)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(50));
            WaitForSingleObject(mutex, INFINITE);
            publish(block, sequence);
            SetEvent(fresh);
            SignalObjectAndWait(mutex, ack, 1000, FALSE); // releases the mutex, waits for the child
        }
    }

    void Telemetry::publish(TelemetryBlock* block, unsigned sequence)
    {
        block->sequence = sequence;
        for (int i = 0; i < 4; ++i)
            block->values[i] = sequence * 0.1 + i;
    }

    void LogCollector::run(std::stop_token stop)
    {
        HANDLE slot = CreateMailslotW(mailslotName(GetCurrentProcessId()).c_str(), 0, MAILSLOT_WAIT_FOREVER, nullptr);
        char line[256];
        while (!stop.stop_requested())
        {
            DWORD read = 0;
            if (ReadFile(slot, line, sizeof(line), &read, nullptr))
                ++m_lines;
        }
    }

    namespace child
    {
        namespace
        {
            class Calculator
            {
            public:
                static double evaluate(double x, double y) { return series(x, y, 40); }

            private:
                static double series(double x, double y, int terms)
                {
                    double sum = 0, term = 1;
                    for (int i = 1; i <= terms; ++i)
                    {
                        term *= y / i;
                        sum += term * x;
                    }
                    return sum;
                }
            };

            // The pipe server: answers each request; with --child-stall-after it stops answering.
            class PipeServer
            {
            public:
                void run()
                {
                    HANDLE pipe = CreateNamedPipeW(pipeName(g_options.parentPid).c_str(), PIPE_ACCESS_DUPLEX,
                        PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT, 1, 512, 512, 0, nullptr);
                    ConnectNamedPipe(pipe, nullptr);
                    ULONGLONG start = GetTickCount64();
                    for (;;)
                    {
                        double request[2];
                        DWORD done = 0;
                        if (!ReadFile(pipe, request, sizeof(request), &done, nullptr))
                            return;
                        if (g_options.childStallAfter > 0 && secondsSince(start) >= g_options.childStallAfter)
                            Sleep(INFINITE); // the bug: no answer any more
                        double answer = Calculator::evaluate(request[0], request[1]);
                        WriteFile(pipe, &answer, sizeof(answer), &done, nullptr);
                    }
                }
            };

            // Reads the parent's telemetry when the named event says it is new, acknowledges it.
            class TelemetryReader
            {
            public:
                void run()
                {
                    DWORD pid = g_options.parentPid;
                    HANDLE mapping = nullptr, mutex = nullptr, fresh = nullptr, ack = nullptr;
                    while (!(mapping = OpenFileMappingW(FILE_MAP_READ, FALSE, objectName(L"telemetry", pid).c_str())))
                        Sleep(100);
                    mutex = OpenMutexW(SYNCHRONIZE | MUTEX_MODIFY_STATE, FALSE, objectName(L"telemetry_mutex", pid).c_str());
                    fresh = OpenEventW(SYNCHRONIZE, FALSE, objectName(L"telemetry_new", pid).c_str());
                    ack = OpenSemaphoreW(SEMAPHORE_MODIFY_STATE, FALSE, objectName(L"telemetry_ack", pid).c_str());
                    auto* block = static_cast<const TelemetryBlock*>(MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, sizeof(TelemetryBlock)));
                    for (;;)
                    {
                        WaitForSingleObject(fresh, INFINITE);
                        WaitForSingleObject(mutex, INFINITE);
                        m_last = *block;
                        ReleaseMutex(mutex);
                        ReleaseSemaphore(ack, 1, nullptr);
                    }
                }

            private:
                TelemetryBlock m_last;
            };

            // Writes a log line to the parent's mailslot twice a second.
            class LogWriter
            {
            public:
                void run()
                {
                    HANDLE slot;
                    while ((slot = CreateFileW(mailslotName(g_options.parentPid).c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr)) == INVALID_HANDLE_VALUE)
                        Sleep(100);
                    for (unsigned n = 0;; ++n)
                    {
                        char line[64];
                        int length = std::snprintf(line, sizeof(line), "child: %u requests ok", n);
                        DWORD written = 0;
                        WriteFile(slot, line, static_cast<DWORD>(length), &written, nullptr);
                        Sleep(500);
                    }
                }
            };
        }

        int childMain()
        {
            HANDLE parent = OpenProcess(SYNCHRONIZE, FALSE, g_options.parentPid);
            PipeServer server;
            TelemetryReader reader;
            LogWriter writer;
            std::thread serverThread([&] { server.run(); });
            std::thread readerThread([&] { reader.run(); });
            std::thread writerThread([&] { writer.run(); });
            WaitForSingleObject(parent, static_cast<DWORD>(g_options.runtime * 1000)); // ends with the parent
            ExitProcess(0);
        }
    }
}
