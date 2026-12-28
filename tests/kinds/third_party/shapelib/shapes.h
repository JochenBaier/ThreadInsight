// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once
#include <atomic>
#include <thread>

namespace shapelib
{
    class Loader
    {
    public:
        void Run();
        void Stop() { m_running = false; }
        // A second thread, its lambda passed through a std::function (deeper below std::thread's _Invoke in a Debug
        // build: _Invoke → invoke → _Func_class::operator() → _Do_call → invoke → the lambda).
        std::thread StartFlusher();

    private:
        void FlushLoop();
        int Flush();

        std::atomic<bool> m_running{true};
        double m_total = 0;
    };
}
