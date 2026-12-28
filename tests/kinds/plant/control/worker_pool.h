// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "../common.h"

#include <deque>
#include <latch>
#include <mutex>
#include <semaphore>
#include <vector>

namespace plant::control
{
    struct Job
    {
        unsigned cycle = 0;
        unsigned chunk = 0;
        unsigned size = 0;
    };

    // Runs the jobs of a cycle on the Windows thread pool (SubmitThreadpoolWork). At most two run at
    // a time (std::counting_semaphore); the scheduler waits until all are done (std::latch).
    class WorkerPool
    {
    public:
        WorkerPool();
        void runCycle(const std::vector<Job>& jobs);

    private:
        static void CALLBACK work(PTP_CALLBACK_INSTANCE, void* self, PTP_WORK);
        void executeNext();

        std::mutex m_mutex;
        std::deque<Job> m_queue;
        std::latch* m_done = nullptr;
        std::counting_semaphore<2> m_slots{ 2 };
        PTP_WORK m_work;
    };
}
