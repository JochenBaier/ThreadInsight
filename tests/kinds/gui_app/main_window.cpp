// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "main_window.h"
#include "prime_worker.h"

namespace gui
{
    namespace
    {
        constexpr UINT_PTR kAnimationTimer = 1, kQuitTimer = 2;
    }

    MainWindow::MainWindow(HINSTANCE instance, double runtimeSeconds) : m_runtime(runtimeSeconds)
    {
        WNDCLASSW wc{};
        wc.lpfnWndProc = windowProc;
        wc.hInstance = instance;
        wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
        wc.hbrBackground = reinterpret_cast<HBRUSH>(COLOR_WINDOW + 1);
        wc.lpszClassName = L"GuiAppWindow";
        RegisterClassW(&wc);
        m_window = CreateWindowExW(0, wc.lpszClassName, L"gui_app (Thread::Insight test)", WS_OVERLAPPEDWINDOW,
            CW_USEDEFAULT, CW_USEDEFAULT, 520, 200, nullptr, nullptr, instance, this);
    }

    void MainWindow::show()
    {
        ShowWindow(m_window, SW_SHOWNOACTIVATE); // don't take the focus from whoever runs the test
        SetTimer(m_window, kAnimationTimer, 50, nullptr);
        SetTimer(m_window, kQuitTimer, UINT(m_runtime * 1000), nullptr);
    }

    LRESULT CALLBACK MainWindow::windowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
    {
        if (message == WM_NCCREATE)
        {
            auto created = reinterpret_cast<MainWindow*>(reinterpret_cast<CREATESTRUCTW*>(lParam)->lpCreateParams);
            created->m_window = window; // CreateWindowExW has not returned yet
            SetWindowLongPtrW(window, GWLP_USERDATA, LONG_PTR(created));
        }
        auto self = reinterpret_cast<MainWindow*>(GetWindowLongPtrW(window, GWLP_USERDATA));
        return self ? self->handle(message, wParam, lParam) : DefWindowProcW(window, message, wParam, lParam);
    }

    LRESULT MainWindow::handle(UINT message, WPARAM wParam, LPARAM lParam)
    {
        switch (message)
        {
        case WM_TIMER:
            if (wParam == kQuitTimer)
                DestroyWindow(m_window);
            else
                onTimer();
            return 0;
        case WM_PRIMES_FOUND:
            onPrimesFound(uint64_t(wParam), uint64_t(lParam));
            return 0;
        case WM_PAINT:
            onPaint();
            return 0;
        case WM_DESTROY:
            PostQuitMessage(0);
            return 0;
        }
        return DefWindowProcW(m_window, message, wParam, lParam);
    }

    void MainWindow::onTimer()
    {
        m_position = (m_position + 4) % 480;
        if (m_worker)
            m_worker->resume();
        InvalidateRect(m_window, nullptr, FALSE);
    }

    void MainWindow::onPrimesFound(uint64_t found, uint64_t last)
    {
        m_found = found;
        m_last = last;
        InvalidateRect(m_window, nullptr, FALSE);
    }

    void MainWindow::onPaint()
    {
        PAINTSTRUCT ps;
        HDC dc = BeginPaint(m_window, &ps);
        RECT area;
        GetClientRect(m_window, &area);
        FillRect(dc, &area, reinterpret_cast<HBRUSH>(COLOR_WINDOW + 1));
        drawBar(dc, area);
        drawStatus(dc, area);
        EndPaint(m_window, &ps);
    }

    void MainWindow::drawBar(HDC dc, const RECT& area) const
    {
        RECT bar{ area.left + 10 + m_position, area.top + 20, area.left + 40 + m_position, area.top + 50 };
        HBRUSH brush = CreateSolidBrush(RGB(0x2F, 0x6F, 0xB5));
        FillRect(dc, &bar, brush);
        DeleteObject(brush);
    }

    void MainWindow::drawStatus(HDC dc, const RECT& area) const
    {
        const std::wstring text = L"primes found: " + std::to_wstring(m_found) + L", last: " + std::to_wstring(m_last);
        TextOutW(dc, area.left + 10, area.top + 80, text.c_str(), int(text.size()));
    }

    int MessageLoop::run()
    {
        MSG msg;
        while (GetMessageW(&msg, nullptr, 0, 0) > 0)
        {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        return int(msg.wParam);
    }
}
