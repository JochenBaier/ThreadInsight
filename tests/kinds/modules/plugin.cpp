// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// plugin.dll: loaded and unloaded at run time (LoadLibrary / FreeLibrary) by modules.exe --plugin.
// Plugin_Start starts its own worker thread "PluginScan" (scanning every 100 ms), Plugin_Stop ends
// it (the host calls it before FreeLibrary).

#include <windows.h>

#include <atomic>
#include <chrono>
#include <thread>

namespace plugin
{
    class Scanner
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
            SetThreadDescription(GetCurrentThread(), L"PluginScan");
            while (!m_stop)
            {
                scan();
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
            }
        }

        void scan()
        {
            for (int i = 0; i < 1000; ++i)
                m_sum += i % 7;
            report();
        }

        void report() { std::this_thread::sleep_for(std::chrono::milliseconds(2)); }

        std::atomic<bool> m_stop{ false };
        std::thread m_thread;
        long long m_sum = 0;
    };

    Scanner* g_scanner = nullptr;
}

extern "C" __declspec(dllexport) void Plugin_Start()
{
    plugin::g_scanner = new plugin::Scanner;
    plugin::g_scanner->start();
}

extern "C" __declspec(dllexport) void Plugin_Stop()
{
    plugin::g_scanner->stop();
    delete plugin::g_scanner;
    plugin::g_scanner = nullptr;
}
