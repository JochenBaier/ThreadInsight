// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "../common.h"
#include "../util/signals.h"
#include "planning/cycle_planner.h"
#include "worker_pool.h"

#include <stop_token>
#include <thread>

namespace plant::control
{
    // The control cycle: a waitable timer every 50 ms, then the cycle's jobs on the worker pool;
    // the heartbeat after each cycle, maintenance (an APC) every 10th, a new configuration every 40th.
    class Scheduler
    {
    public:
        Scheduler(WorkerPool& pool, util::Heartbeat& heartbeat, util::ApcWorker& maintenance, util::ConfigWatcher& config)
            : m_pool(pool), m_heartbeat(heartbeat), m_maintenance(maintenance), m_config(config) {}
        void start() { m_thread = std::jthread([this](std::stop_token stop) { run(stop); }); }

    private:
        void run(std::stop_token stop);
        void onTick(unsigned cycle);

        WorkerPool& m_pool;
        util::Heartbeat& m_heartbeat;
        util::ApcWorker& m_maintenance;
        util::ConfigWatcher& m_config;
        planning::CyclePlanner m_planner;
        std::jthread m_thread;
    };
}
