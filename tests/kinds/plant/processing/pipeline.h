// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "../common.h"
#include "analysis.h"
#include "filters.h"

#include <deque>
#include <future>
#include <stop_token>
#include <thread>
#include <vector>

namespace plant::storage
{
    class Recorder;
}

namespace plant::processing
{
    // The processing thread: batches in a queue guarded by a CRITICAL_SECTION and counted by a
    // Win32 semaphore (ReleaseSemaphore / WaitForSingleObject). Each batch is filtered, analysed,
    // recorded and shown; its result goes back through a std::promise. A high result is an alarm
    // for the HMI's alarm thread (PostThreadMessage), every result goes to its display (PostMessage).
    class Pipeline
    {
    public:
        Pipeline(storage::Recorder& recorder, HANDLE alive);
        void start();
        void connectHmi(HWND display, DWORD alarmThread);
        std::future<double> push(std::vector<double> values);

    private:
        struct Batch
        {
            std::vector<double> values;
            std::promise<double> result;
        };

        void run(std::stop_token stop);
        double process(const std::vector<double>& values);
        void publish(double result);

        CRITICAL_SECTION m_lock;
        std::deque<Batch> m_batches;
        HANDLE m_items;
        filters::FilterChain m_filters;
        analysis::Analyzer m_analyzer;
        storage::Recorder& m_recorder;
        HANDLE m_alive;
        HWND m_display = nullptr;
        DWORD m_alarmThread = 0;
        std::jthread m_thread;
    };
}
