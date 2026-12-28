// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "worker_pool.h"
#include "../util/math.h"

namespace plant::control
{
    namespace
    {
        // The work of a job: a few levels of own calls down to the math helpers.
        class Kernel
        {
        public:
            double integrate(const Job& job)
            {
                double state = job.chunk;
                for (unsigned i = 0; i < job.size; ++i)
                    state = step(state, i);
                return state;
            }

        private:
            double step(double state, unsigned i)
            {
                return util::math::clampValue(state * 0.999 + (i % 7) * 0.01, -1e6, 1e6);
            }
        };

        class JobRunner
        {
        public:
            void run(const Job& job)
            {
                Kernel kernel;
                volatile double result = kernel.integrate(job);
                (void)result;
            }
        };
    }

    WorkerPool::WorkerPool() : m_work(CreateThreadpoolWork(work, this, nullptr)) {}

    void WorkerPool::runCycle(const std::vector<Job>& jobs)
    {
        std::latch done(static_cast<std::ptrdiff_t>(jobs.size()));
        {
            std::lock_guard lock(m_mutex);
            m_done = &done;
            m_queue.insert(m_queue.end(), jobs.begin(), jobs.end());
        }
        for (std::size_t i = 0; i < jobs.size(); ++i)
            SubmitThreadpoolWork(m_work);
        done.wait();
    }

    void CALLBACK WorkerPool::work(PTP_CALLBACK_INSTANCE, void* self, PTP_WORK)
    {
        static_cast<WorkerPool*>(self)->executeNext();
    }

    void WorkerPool::executeNext()
    {
        Job job;
        std::latch* done;
        {
            std::lock_guard lock(m_mutex);
            job = m_queue.front();
            m_queue.pop_front();
            done = m_done;
        }
        m_slots.acquire();
        JobRunner().run(job);
        m_slots.release();
        done->count_down();
    }
}
