// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// plugin2.dll: like plugin.dll (loaded by modules.exe --plugin every other time), at the same fixed base:
// where plugin.dll was. Its functions are not plugin.dll's (cached by address, they were named so).
// Plugin_Start starts its own worker thread "PluginIndex" (indexing every 100 ms), Plugin_Stop ends
// it (the host calls it before FreeLibrary).

#include <windows.h>

#include <atomic>
#include <chrono>
#include <thread>

namespace plugin2
{
    class Indexer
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
            SetThreadDescription(GetCurrentThread(), L"PluginIndex");
            while (!m_stop)
            {
                index();
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
            }
        }

        void index()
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

    Indexer* g_scanner = nullptr;
}

extern "C" __declspec(dllexport) void Plugin_Start()
{
    plugin2::g_scanner = new plugin2::Indexer;
    plugin2::g_scanner->start();
}

extern "C" __declspec(dllexport) void Plugin_Stop()
{
    plugin2::g_scanner->stop();
    delete plugin2::g_scanner;
    plugin2::g_scanner = nullptr;
}
