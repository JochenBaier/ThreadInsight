// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <stop_token>
#include <thread>
#include <vector>

namespace plant::jobs
{
    // Short-lived threads, like a test that starts its connection threads per test case: batches of
    // threads that end after 1.5 s, by turns report jobs and export jobs. The runtime gives a new
    // thread the slot of one that ended. With --job-threads <n> a batch has n threads and the next
    // batch starts 1 s after the last one, before it ended: many threads at once.
    class JobStarter
    {
    public:
        void start() { m_thread = std::jthread([this](std::stop_token stop) { run(stop); }); }

    private:
        void run(std::stop_token stop);
        std::vector<std::thread> startBatch(unsigned batch, unsigned count);

        std::jthread m_thread;
    };

    class ReportJob
    {
    public:
        void run(unsigned id);

    private:
        double collect(unsigned id);
    };

    class ExportJob
    {
    public:
        void run(unsigned id);

    private:
        double write(unsigned id);
    };
}
