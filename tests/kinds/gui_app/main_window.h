// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <windows.h>

#include <cstdint>
#include <string>

namespace gui
{
    class PrimeWorker;

    // The window: a moving bar (WM_TIMER every 50 ms), the worker's progress (WM_PRIMES_FOUND),
    // painted in WM_PAINT. Closes itself after the run time.
    class MainWindow
    {
    public:
        MainWindow(HINSTANCE instance, double runtimeSeconds);

        HWND handle() const { return m_window; }
        void setWorker(PrimeWorker* worker) { m_worker = worker; }
        void show();

    private:
        static LRESULT CALLBACK windowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam);
        LRESULT handle(UINT message, WPARAM wParam, LPARAM lParam);
        void onTimer();
        void onPrimesFound(uint64_t found, uint64_t last);
        void onPaint();
        void drawBar(HDC dc, const RECT& area) const;
        void drawStatus(HDC dc, const RECT& area) const;

        HWND m_window = nullptr;
        PrimeWorker* m_worker = nullptr;
        int m_position = 0;
        uint64_t m_found = 0, m_last = 0;
        double m_runtime;
    };

    // GetMessage / TranslateMessage / DispatchMessage until WM_QUIT.
    class MessageLoop
    {
    public:
        int run();
    };
}
