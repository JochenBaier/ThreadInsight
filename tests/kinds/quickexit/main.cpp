// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// quickexit: a small program whose main is over in a moment, as a test of a library. Global
// objects with constructors and destructors (run before and after main), a worker thread that
// handles a few jobs and ends before main returns, and after main a global destructor that waits
// --linger seconds (a program that does not end at once: its exit is slow, or hangs). A second
// thread polls until the process ends (nobody stops it: ExitProcess ends it).

#include <windows.h>

extern "C" __declspec(dllimport) void QD_Start();
extern "C" __declspec(dllimport) int QD_Call();
extern "C" __declspec(dllimport) void QD_Stop();

#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <thread>

namespace quickexit
{
    class Registry
    {
    public:
        Registry() { add(); }
        ~Registry() { remove(); }

    private:
        void add() { ++m_count; }
        void remove() { --m_count; }
        int m_count = 0;
    };

    class Settings
    {
    public:
        Settings() { load(); }
        ~Settings() { save(); }

    private:
        void load() { m_value = 1; }
        void save() { m_value = 0; }
        int m_value = 0;
    };

    // Keeps the process after main: its destructor waits.
    class Linger
    {
    public:
        ~Linger() { wait(); }
        double seconds = 0;

    private:
        void wait() { Sleep(static_cast<DWORD>(seconds * 1000)); }
    };

    // Made first, destroyed last: the other destructors have run while it waits.
    Linger g_linger;
    Registry g_registry;
    Settings g_settings;

    class Worker
    {
    public:
        void run()
        {
            for (int i = 0; i < 10; i++)
                handle(i);
        }

    private:
        void handle(int job) { Sleep(10 + job % 3); }
    };

    void startAndStop()
    {
        Worker worker;
        std::thread t([&] { worker.run(); });
        t.join();
    }

    // A thread a library starts and nobody stops: it runs until the process ends (ExitProcess ends it).
    class Poller
    {
    public:
        void run()
        {
            for (;;)
                poll();
        }

    private:
        void poll() { Sleep(20); }
    };

    Poller g_poller;

    void startForever()
    {
        std::thread([] { g_poller.run(); }).detach();
    }
}

int main(int argc, char** argv)
{
    for (int i = 1; i + 1 < argc; i++)
        if (std::string_view(argv[i]) == "--linger")
            quickexit::g_linger.seconds = std::atof(argv[++i]);
    quickexit::startAndStop();
    quickexit::startForever();
    QD_Start();
    for (int i = 0; i < 5; i++)
        QD_Call();
    QD_Stop();
    std::printf("main done\n");
    return 0;
}
