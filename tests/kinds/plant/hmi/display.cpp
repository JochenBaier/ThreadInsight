// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "display.h"
#include "../util/math.h"

#include <future>

namespace plant::hmi
{
    HWND Display::start()
    {
        std::promise<HWND> created;
        auto window = created.get_future();
        m_thread = std::thread([this, &created] { run(created); });
        return window.get();
    }

    void Display::run(std::promise<HWND>& created)
    {
        WNDCLASSW cls{};
        cls.lpfnWndProc = windowProc;
        cls.hInstance = GetModuleHandleW(nullptr);
        cls.lpszClassName = L"plant_display";
        RegisterClassW(&cls);
        HWND window = CreateWindowExW(0, cls.lpszClassName, L"", 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, cls.hInstance, nullptr);
        SetWindowLongPtrW(window, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(this));
        SetTimer(window, 1, 100, nullptr);
        created.set_value(window);
        MSG msg;
        while (GetMessageW(&msg, nullptr, 0, 0) > 0)
            DispatchMessageW(&msg);
    }

    LRESULT CALLBACK Display::windowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam)
    {
        auto* self = reinterpret_cast<Display*>(GetWindowLongPtrW(window, GWLP_USERDATA));
        if (self && message == WM_TIMER)
        {
            self->onTimer();
            return 0;
        }
        if (self && message == WmResult)
        {
            self->onResult(lParam / 1000.0);
            return 0;
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    void Display::onTimer()
    {
        volatile double shown = Panel::render(m_values.snapshot());
        (void)shown;
        if (++m_ticks % 30 == 0)
            SetEvent(m_alarmReset); // the operator acknowledges the alarms every 3 s
    }

    void Display::onResult(double result)
    {
        m_trend.push_back(result);
        if (m_trend.size() > 200)
            m_trend.erase(m_trend.begin());
    }

    double Panel::render(const std::vector<double>& values)
    {
        double sum = 0;
        for (double v : values)
            sum += gauge(v);
        return sum;
    }

    double Panel::gauge(double value)
    {
        return util::math::clampValue(value * 100, 0, 100);
    }

    DWORD AlarmPanel::start()
    {
        std::promise<DWORD> ready;
        auto id = ready.get_future();
        m_thread = std::thread([this, &ready] { run(ready); });
        return id.get();
    }

    void AlarmPanel::run(std::promise<DWORD>& ready)
    {
        MSG msg;
        PeekMessageW(&msg, nullptr, 0, 0, PM_NOREMOVE); // creates the thread's message queue
        ready.set_value(GetCurrentThreadId());
        for (;;)
        {
            DWORD result = MsgWaitForMultipleObjects(1, &m_reset, FALSE, INFINITE, QS_POSTMESSAGE);
            if (result == WAIT_OBJECT_0)
                acknowledge();
            else
                while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
                    if (msg.message == WmAlarm)
                        raise(msg.lParam);
        }
    }

    void AlarmPanel::raise(LPARAM value)
    {
        if (++m_open % 50 == 1)
            std::printf("alarm: result %lld\n", static_cast<long long>(value));
    }

    void AlarmPanel::acknowledge()
    {
        m_open = 0;
    }
}
