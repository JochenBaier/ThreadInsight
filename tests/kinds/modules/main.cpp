// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// modules: a program of two modules. modules.exe has threads in two namespaces (app::net: three
// pollers fetching rows from a database every 50 ms; app::ui: a screen refresh every 200 ms that fetches
// a few too), dbclient.dll its own worker thread "DbWorker". For the parallel stacks page's groups per
// module (exe, dll) and namespace, and a thread's own name. With --plugin a loader thread loads
// plugin.dll (LoadLibrary), whose Plugin_Start starts the dll's own thread "PluginScan", unloads it
// after 10 s (Plugin_Stop, FreeLibrary), waits 5 s, and so on: a module that comes and goes. With --gap
// also half a second without a plugin between its two builds.
// With --legacy the pollers also call legacy_read() in legacy.dll, which is delay-loaded: the first
// poller's call loads it, and the dll's global object starts its thread "LegacyPoll" in the loader.

#include "legacy.h"
#include "dbclient.h"
#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <string_view>
#include <thread>
#include <vector>

namespace app::net
{
    std::atomic<bool> g_legacy{ false };

    class Poller
    {
    public:
        Poller(db::Client& client, int rows) : m_client(client), m_rows(rows) {}

        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                m_sum += m_client.fetchRows(m_rows);
                if (g_legacy)
                    m_sum += legacy_read(m_rows);
                std::this_thread::sleep_for(std::chrono::milliseconds(50));
            }
        }

    private:
        db::Client& m_client;
        int m_rows;
        long long m_sum = 0;
    };
}

namespace app::ui
{
    class Screen
    {
    public:
        explicit Screen(db::Client& client) : m_client(client) {}

        void run(const std::atomic<bool>& stop)
        {
            SetThreadDescription(GetCurrentThread(), L"UiRefresh");
            while (!stop)
            {
                refresh();
                std::this_thread::sleep_for(std::chrono::milliseconds(200));
            }
        }

    private:
        void refresh()
        {
            m_shown = m_client.fetchRows(3);
            draw();
        }

        void draw() { std::this_thread::sleep_for(std::chrono::milliseconds(5)); }

        db::Client& m_client;
        int m_shown = 0;
    };
}

namespace app::host
{
    // A plugin swapped while the program runs: plugin.dll copied to swap\plugin.dll and loaded for
    // 10 s; unloaded, and right away (within a second: the viewer checks the modules once a second)
    // its other build v2\plugin.dll copied over it and loaded for 10 s: the same path and fixed base,
    // other code. Then, after 5 s, plugin2.dll (the same fixed base too) for 10 s; and again.
    class Loader
    {
    public:
        bool gap = false; // half a second without a plugin between the two builds: the viewer looks meanwhile

        void run(const std::atomic<bool>& stop)
        {
            CreateDirectoryW(L"swap", nullptr);
            while (!stop)
            {
                if (!CopyFileW(L"plugin.dll", L"swap\\plugin.dll", FALSE) || !runPlugin(L"swap\\plugin.dll", stop))
                    return;
                if (gap)
                    Sleep(500);
                if (!CopyFileW(L"v2\\plugin.dll", L"swap\\plugin.dll", FALSE) || !runPlugin(L"swap\\plugin.dll", stop))
                    return;
                wait(stop, 5);
                if (!runPlugin(L"plugin2.dll", stop))
                    return;
                wait(stop, 5);
            }
        }

    private:
        static bool runPlugin(const wchar_t* path, const std::atomic<bool>& stop)
        {
            HMODULE plugin = LoadLibraryW(path);
            if (!plugin)
                return false;
            auto start = reinterpret_cast<void (*)()>(GetProcAddress(plugin, "Plugin_Start"));
            auto end = reinterpret_cast<void (*)()>(GetProcAddress(plugin, "Plugin_Stop"));
            start();
            wait(stop, 10);
            end();
            FreeLibrary(plugin);
            return true;
        }

        static void wait(const std::atomic<bool>& stop, int seconds)
        {
            for (int i = 0; i < seconds * 10 && !stop; ++i)
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    std::printf("modules: %.0f s, modules.exe (app::net, app::ui) and dbclient.dll\n", runtime);

    for (int i = 1; i < argc; ++i)
        if (std::string_view(argv[i]) == "--legacy")
            app::net::g_legacy = true;
    db::Client client;
    std::vector<app::net::Poller> pollers;
    for (int i = 0; i < 3; ++i)
        pollers.emplace_back(client, 10 + i);
    app::ui::Screen screen(client);
    std::atomic<bool> stop{ false };
    std::vector<std::thread> threads;
    for (auto& p : pollers)
        threads.emplace_back([&p, &stop] { p.run(stop); });
    threads.emplace_back([&] { screen.run(stop); });
    app::host::Loader loader;
    for (int i = 1; i < argc; ++i)
        if (std::string_view(argv[i]) == "--gap")
            loader.gap = true;
    for (int i = 1; i < argc; ++i)
        if (std::string_view(argv[i]) == "--plugin")
            threads.emplace_back([&] { loader.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    for (auto& t : threads)
        t.join();
    return 0;
}
