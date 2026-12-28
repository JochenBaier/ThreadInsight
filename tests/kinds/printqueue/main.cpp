// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// printapp: a test program for printlib.dll, an office whose clerks print. main starts the office's
// thread, which writes a log line every second and starts the clerks' threads. Each clerk opens a
// printer (Print_Open: the library's io_context thread), starts a document (Print_StartDocument),
// then prints one of four items picked at random (Print_Text, _Image, _Table, _Label) and sleeps a
// random time, until the end; Print_Close at the end. printapp starts printersim.exe (next to it)
// as the printer.
//   --threads N    clerks (default 1)
//   --max-sleep MS longest sleep between items (default 2000, shortest 100)
//   --port P       the printer's port (default 47130)
//   --runtime S    seconds to run (default 3600)

#include "printlib.h"
#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <random>
#include <string>
#include <thread>
#include <vector>

namespace app
{
    // The program's log: a global object whose constructor (own code) runs before main.
    class Log
    {
    public:
        Log() { m_start = Now(); Open(); }
        static unsigned long long Now() { return GetTickCount64(); }

    private:
        void Open() { m_console = GetStdHandle(STD_OUTPUT_HANDLE); }
        HANDLE m_console = nullptr;
        unsigned long long m_start = 0;
    };
    Log g_log;

    // The program's C callback for the library (set through Print_SetHandlers): the library's io_context
    // thread calls it for every answer. Short, no OS call.
    std::atomic<long long> g_answers{ 0 };
    void OnPagePrinted(int printerNr, int value, void* context)
    {
        g_answers += printerNr + value;
        static_cast<std::atomic<int>*>(context)->fetch_add(1);
    }

    // A clerk: its own std::thread, started in the constructor.
    class Clerk
    {
    public:
        Clerk(int seed, int maxSleepMs, const std::atomic<bool>& running)
            : m_engine(seed), m_maxSleepMs(maxSleepMs), m_running(running), m_thread([this] { run(); })
        {
        }
        ~Clerk() { m_thread.join(); }

    private:
        void run()
        {
            int printerNr = Print_Open();
            Print_Handlers handlers{ OnPagePrinted, &m_answers };
            Print_SetHandlers(printerNr, &handlers);
            int document = Print_StartDocument(printerNr);
            while (m_running)
            {
                int n = std::uniform_int_distribution<int>(0, 3)(m_engine);
                if (n == 0)
                    m_sum += Print_Text(document);
                else if (n == 1)
                    m_sum += Print_Image(document);
                else if (n == 2)
                    m_sum += Print_Table(document);
                else
                    m_sum += Print_Label(document);
                int sleepMs = std::uniform_int_distribution<int>(100, m_maxSleepMs)(m_engine);
                std::this_thread::sleep_for(std::chrono::milliseconds(sleepMs));
            }
            Print_Close(printerNr);
        }

        std::mt19937 m_engine;
        std::atomic<int> m_answers{ 0 };
        int m_maxSleepMs;
        const std::atomic<bool>& m_running;
        long long m_sum = 0;
        std::thread m_thread; // last: the thread starts when the rest is ready
    };

    // Starts the clerks, then writes a log line every second.
    class Office
    {
    public:
        Office(int threads, int maxSleepMs) : m_threads(threads), m_maxSleepMs(maxSleepMs) {}

        void run(const std::atomic<bool>& running)
        {
            std::vector<std::unique_ptr<Clerk>> clerks;
            Start(clerks, running);
            HANDLE log = CreateFileW(L"printapp.log", GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, 0, nullptr);
            for (int second = 0; running; ++second)
            {
                WriteLog(log, second);
                std::this_thread::sleep_for(std::chrono::seconds(1));
            }
            CloseHandle(log);
        } // joins the clerks

    private:
        // Once at the start: a burst of small calls (more events than a ring holds before the viewer
        // reads it: events lost in the middle of this call), the settings read twice, the
        // clerks started.
        void Start(std::vector<std::unique_ptr<Clerk>>& clerks, const std::atomic<bool>& running)
        {
            Sleep(200); // the viewer reads this call's start first: the events are lost during the call
            Warmup();
            m_timeoutMs = ReadSetting() + ReadSetting();
            for (int i = 0; i < m_threads; ++i)
                clerks.push_back(std::make_unique<Clerk>(7 + i, m_maxSleepMs, running));
        }
        static void Warmup()
        {
            unsigned sum = 0;
            for (unsigned i = 0; i < 300000; ++i)
                sum += Mix(i);
            g_warm = sum;
        }
        static unsigned Mix(unsigned i) { return i * 2654435761u >> 7; }
        static int ReadSetting()
        {
            HANDLE file = CreateFileW(L"printlib.ini", GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
            if (file == INVALID_HANDLE_VALUE)
                return 0;
            char text[16] = {};
            DWORD read = 0;
            ReadFile(file, text, sizeof(text) - 1, &read, nullptr);
            CloseHandle(file);
            return std::atoi(text);
        }
        static inline volatile unsigned g_warm = 0;
        int m_timeoutMs = 0;

        static void WriteLog(HANDLE log, int second)
        {
            std::string line = "running " + std::to_string(second) + " s\r\n";
            DWORD written = 0;
            WriteFile(log, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
        }

        int m_threads;
        int m_maxSleepMs;
    };

    // printersim.exe next to this program, as the printer.
    PROCESS_INFORMATION StartPrinter(int port)
    {
        wchar_t path[MAX_PATH];
        GetModuleFileNameW(nullptr, path, MAX_PATH);
        if (wchar_t* slash = wcsrchr(path, L'\\'))
            wcscpy_s(slash + 1, MAX_PATH - (slash + 1 - path), L"printersim.exe");
        std::wstring command = L"\"" + std::wstring(path) + L"\" --port " + std::to_wstring(port);
        STARTUPINFOW startup = { sizeof(startup) };
        PROCESS_INFORMATION process = {};
        if (!CreateProcessW(nullptr, command.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &startup, &process))
            std::printf("printapp: printersim.exe not started (error %lu)\n", GetLastError());
        return process;
    }
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    int threads = 1, maxSleepMs = 2000, port = 47130;
    for (int i = 1; i + 1 < argc; ++i)
    {
        if (std::strcmp(argv[i], "--threads") == 0)
            threads = std::atoi(argv[i + 1]);
        else if (std::strcmp(argv[i], "--max-sleep") == 0)
            maxSleepMs = std::atoi(argv[i + 1]);
        else if (std::strcmp(argv[i], "--port") == 0)
            port = std::atoi(argv[i + 1]);
    }
    std::printf("printapp: %.0f s, %d clerk(s), printersim on port %d\n", runtime, threads, port);
    SetEnvironmentVariableA("PRINTLIB_PORT", std::to_string(port).c_str());
    auto printer = app::StartPrinter(port);
    Sleep(300); // the printer listening

    std::atomic<bool> running{ true };
    app::Office runner(threads, maxSleepMs);
    std::thread runnerThread([&] { runner.run(running); });
    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    running = false;
    runnerThread.join();
    if (printer.hProcess)
    {
        TerminateProcess(printer.hProcess, 0);
        CloseHandle(printer.hProcess);
        CloseHandle(printer.hThread);
    }
    return 0;
}
