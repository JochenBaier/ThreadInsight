// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "stats.h"

#include <chrono>
#include <thread>

namespace files
{
    StatsReporter::StatsReporter(const Acquisition& acquisition, const RotatingCsvSink& sink, const std::string& logPath)
        : m_acquisition(acquisition), m_sink(sink)
    {
        fopen_s(&m_log, logPath.c_str(), "a");
    }

    StatsReporter::~StatsReporter()
    {
        if (m_log)
            std::fclose(m_log);
    }

    void StatsReporter::run(const std::atomic<bool>& stop)
    {
        const auto start = std::chrono::steady_clock::now();
        while (!stop)
        {
            std::this_thread::sleep_for(std::chrono::seconds(2));
            report(std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count());
        }
    }

    void StatsReporter::report(double seconds)
    {
        const double mb = m_sink.bytesWritten() / 1e6;
        std::printf("%.0f s: %llu samples, %.1f MB written (%.2f MB/s)\n", seconds,
            static_cast<unsigned long long>(m_acquisition.samples()), mb, mb / seconds);
        if (m_log)
        {
            std::fprintf(m_log, "%.0f;%llu;%.3f\n", seconds, static_cast<unsigned long long>(m_acquisition.samples()), mb);
            std::fflush(m_log);
        }
    }
}
