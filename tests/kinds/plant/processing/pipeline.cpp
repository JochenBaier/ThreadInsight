// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "pipeline.h"
#include "../storage/recorder.h"

namespace plant::processing
{
    Pipeline::Pipeline(storage::Recorder& recorder, HANDLE alive)
        : m_items(CreateSemaphoreW(nullptr, 0, 1000, nullptr)), m_recorder(recorder), m_alive(alive)
    {
        InitializeCriticalSection(&m_lock);
    }

    void Pipeline::start()
    {
        m_analyzer.start();
        m_thread = std::jthread([this](std::stop_token stop) { run(stop); });
    }

    void Pipeline::connectHmi(HWND display, DWORD alarmThread)
    {
        m_display = display;
        m_alarmThread = alarmThread;
    }

    std::future<double> Pipeline::push(std::vector<double> values)
    {
        Batch batch{ std::move(values), {} };
        auto result = batch.result.get_future();
        EnterCriticalSection(&m_lock);
        m_batches.push_back(std::move(batch));
        LeaveCriticalSection(&m_lock);
        ReleaseSemaphore(m_items, 1, nullptr);
        return result;
    }

    void Pipeline::run(std::stop_token stop)
    {
        while (!stop.stop_requested())
        {
            if (WaitForSingleObject(m_items, 500) != WAIT_OBJECT_0)
                continue;
            EnterCriticalSection(&m_lock);
            Batch batch = std::move(m_batches.front());
            m_batches.pop_front();
            LeaveCriticalSection(&m_lock);
            double result = process(batch.values);
            batch.result.set_value(result);
            publish(result);
            SetEvent(m_alive);
        }
    }

    double Pipeline::process(const std::vector<double>& values)
    {
        auto filtered = m_filters.apply(values);
        return m_analyzer.analyze(filtered);
    }

    void Pipeline::publish(double result)
    {
        m_recorder.append(result);
        if (m_display)
            PostMessageW(m_display, WmResult, 0, static_cast<LPARAM>(result * 1000));
        if (m_alarmThread && result > 40)
            PostThreadMessageW(m_alarmThread, WmAlarm, 0, static_cast<LPARAM>(result));
    }
}
