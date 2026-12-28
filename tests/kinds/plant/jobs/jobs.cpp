// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "jobs.h"
#include "../common.h"
#include "../util/math.h"

#include <chrono>
#include <vector>

namespace plant::jobs
{
    namespace
    {
        volatile double g_sink;

        template <typename Work>
        void forAWhile(Work work)
        {
            auto end = std::chrono::steady_clock::now() + std::chrono::milliseconds(1500);
            while (std::chrono::steady_clock::now() < end)
            {
                work();
                std::this_thread::sleep_for(std::chrono::milliseconds(10));
            }
        }
    }

    void JobStarter::run(std::stop_token stop)
    {
        unsigned count = g_options.jobThreads;
        bool overlap = count != 4;
        std::vector<std::thread> running;
        for (unsigned batch = 0; !stop.stop_requested(); ++batch)
        {
            auto started = startBatch(batch, count);
            if (overlap)
                std::this_thread::sleep_for(std::chrono::milliseconds(1000)); // the next batch starts before this one ended
            for (auto& t : running)
                t.join();
            running = std::move(started);
            if (!overlap)
            {
                for (auto& t : running)
                    t.join();
                running.clear();
                std::this_thread::sleep_for(std::chrono::milliseconds(500));
            }
        }
        for (auto& t : running)
            t.join();
    }

    // Starts the threads of a batch, by turns report and export jobs.
    std::vector<std::thread> JobStarter::startBatch(unsigned batch, unsigned count)
    {
        std::vector<std::thread> threads;
        for (unsigned i = 0; i < count; ++i)
            if (batch % 2 == 0)
                threads.emplace_back([i] { ReportJob().run(i); });
            else
                threads.emplace_back([i] { ExportJob().run(i); });
        return threads;
    }

    void ReportJob::run(unsigned id)
    {
        forAWhile([&] { g_sink = collect(id); });
    }

    double ReportJob::collect(unsigned id)
    {
        const double values[] = { 1.0 * id, 2.0 }, weights[] = { 0.5, 0.5 };
        return util::math::weightedSum(values, weights, 2);
    }

    void ExportJob::run(unsigned id)
    {
        forAWhile([&] { g_sink = write(id); });
    }

    double ExportJob::write(unsigned id)
    {
        return util::math::clampValue(id * 3.0, 0, 10);
    }
}
