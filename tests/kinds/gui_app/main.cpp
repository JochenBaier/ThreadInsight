// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// gui_app: a Win32 window. The UI thread runs the message loop (GetMessage): a timer moves a bar,
// a background worker counts primes and posts its progress to the window (PostMessage). With
// --ticker, a second message thread (a logger with its own queue) gets a PostThreadMessage every 5 ms
// from a ticker thread: the UI thread's waits are not ended by those posts (they went to another
// thread; the viewer took the last post of all as the UI thread's waker).

#include "main_window.h"
#include "prime_worker.h"

#include <atomic>
#include <cstdlib>
#include <string_view>
#include <thread>

namespace gui
{
    // A thread with a message queue of its own: logs what the ticker posts to it.
    class Logger
    {
    public:
        void run()
        {
            MSG msg;
            PeekMessageW(&msg, nullptr, WM_USER, WM_USER, PM_NOREMOVE); // its queue exists from now on
            m_id = GetCurrentThreadId();
            m_ready = true;
            while (GetMessageW(&msg, nullptr, 0, 0) > 0)
                log(msg.wParam);
        }

        DWORD id() const
        {
            while (!m_ready)
                Sleep(1);
            return m_id;
        }

    private:
        void log(WPARAM tick) { m_last = tick; }

        std::atomic<bool> m_ready{ false };
        DWORD m_id = 0;
        WPARAM m_last = 0;
    };

    // Posts a tick to the logger every 5 ms.
    class Ticker
    {
    public:
        void run(DWORD logger, const std::atomic<bool>& stop)
        {
            for (WPARAM tick = 0; !stop; ++tick)
            {
                PostThreadMessageW(logger, WM_USER, tick, 0);
                Sleep(5);
            }
            PostThreadMessageW(logger, WM_QUIT, 0, 0);
        }
    };
}

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE, PWSTR, int)
{
    double runtime = 30; // a wide program: the arguments are in __wargv (__argv is null)
    bool ticker = false;
    for (int i = 1; i < __argc; ++i)
        if (i + 1 < __argc && std::wstring_view(__wargv[i]) == L"--runtime")
            runtime = _wtof(__wargv[i + 1]);
        else if (std::wstring_view(__wargv[i]) == L"--ticker")
            ticker = true;

    gui::MainWindow window(instance, runtime);
    gui::PrimeWorker worker(window.handle());
    window.setWorker(&worker);
    std::atomic<bool> stop{ false };
    std::thread workerThread([&] { worker.run(stop); });
    gui::Logger logger;
    gui::Ticker tick;
    std::thread loggerThread, tickerThread;
    if (ticker)
    {
        loggerThread = std::thread([&] { logger.run(); });
        tickerThread = std::thread([&] { tick.run(logger.id(), stop); });
    }

    window.show();
    const int result = gui::MessageLoop().run();
    stop = true;
    workerThread.join();
    if (ticker)
    {
        tickerThread.join();
        loggerThread.join();
    }
    return result;
}
