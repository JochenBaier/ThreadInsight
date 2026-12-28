// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "scheduler.h"

namespace plant::control
{
    void Scheduler::run(std::stop_token stop)
    {
        HANDLE timer = CreateWaitableTimerW(nullptr, FALSE, nullptr);
        LARGE_INTEGER due;
        due.QuadPart = -50 * 10000LL; // 50 ms from now, then every 50 ms
        SetWaitableTimer(timer, &due, 50, nullptr, nullptr, FALSE);
        for (unsigned cycle = 1; !stop.stop_requested(); ++cycle)
        {
            WaitForSingleObject(timer, INFINITE);
            onTick(cycle);
        }
        CloseHandle(timer);
    }

    void Scheduler::onTick(unsigned cycle)
    {
        m_pool.runCycle(m_planner.plan(cycle));
        m_heartbeat.beat();
        if (cycle % 10 == 0)
            m_maintenance.post(cycle);
        if (cycle % 40 == 0)
            m_config.bump();
    }
}
