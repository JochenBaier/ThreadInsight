// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// v2\plugin.dll: another build of plugin.dll (as if rebuilt while the program runs): the same file
// and module name, the same fixed base, other code (a Sorter). Loaded by modules.exe --plugin after
// plugin.dll: its functions at plugin.dll's offsets are not plugin.dll's (they took their names).
// Plugin_Start starts its own worker thread "PluginSort" (sorting every 100 ms), Plugin_Stop ends
// it (the host calls it before FreeLibrary).

#include <windows.h>

#include <atomic>
#include <chrono>
#include <thread>

namespace plugin
{
    class Sorter
    {
    public:
        void start() { m_thread = std::thread([this] { run(); }); }

        void stop()
        {
            m_stop = true;
            if (m_thread.joinable())
                m_thread.join();
        }

    private:
        void run()
        {
            SetThreadDescription(GetCurrentThread(), L"PluginSort");
            while (!m_stop)
            {
                sort();
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
            }
        }

        void sort()
        {
            for (int i = 0; i < 2000; ++i)
                m_sum += i % 7;
            report();
        }

        void report() { std::this_thread::sleep_for(std::chrono::milliseconds(2)); }

        std::atomic<bool> m_stop{ false };
        std::thread m_thread;
        long long m_sum = 0;
    };

    Sorter* g_scanner = nullptr;
}

extern "C" __declspec(dllexport) void Plugin_Start()
{
    plugin::g_scanner = new plugin::Sorter;
    plugin::g_scanner->start();
}

extern "C" __declspec(dllexport) void Plugin_Stop()
{
    plugin::g_scanner->stop();
    delete plugin::g_scanner;
    plugin::g_scanner = nullptr;
}
