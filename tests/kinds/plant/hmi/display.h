// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "../common.h"
#include "../sensors/sensor_hub.h"

#include <future>

#include <thread>
#include <vector>

namespace plant::hmi
{
    // The display: a message-only window with its message loop (GetMessage). A timer (SetTimer)
    // refreshes the panel from the latest values every 100 ms; the pipeline posts each result
    // (PostMessage), which goes into the trend.
    class Display
    {
    public:
        Display(sensors::LatestValues& values, HANDLE alarmReset) : m_values(values), m_alarmReset(alarmReset) {}
        HWND start(); // returns once the window exists

    private:
        void run(std::promise<HWND>& created);
        static LRESULT CALLBACK windowProc(HWND window, UINT message, WPARAM wParam, LPARAM lParam);
        void onTimer();
        void onResult(double result);

        sensors::LatestValues& m_values;
        HANDLE m_alarmReset;
        std::vector<double> m_trend;
        unsigned m_ticks = 0;
        std::thread m_thread;
    };

    class Panel
    {
    public:
        static double render(const std::vector<double>& values);

    private:
        static double gauge(double value);
    };

    // The alarm thread: its own message queue (PostThreadMessage from the pipeline) and a reset
    // event, both waited for with MsgWaitForMultipleObjects.
    class AlarmPanel
    {
    public:
        AlarmPanel() : m_reset(CreateEventW(nullptr, FALSE, FALSE, nullptr)) {}
        DWORD start(); // returns the thread id once its queue exists
        HANDLE resetEvent() const { return m_reset; }

    private:
        void run(std::promise<DWORD>& ready);
        void raise(LPARAM value);
        void acknowledge();

        HANDLE m_reset;
        unsigned m_open = 0;
        std::thread m_thread;
    };
}
