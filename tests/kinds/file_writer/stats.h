// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "acquisition.h"
#include "csv_sink.h"

#include <atomic>
#include <cstdio>
#include <string>

namespace files
{
    // Every two seconds: a line on the console and in stats.log (C stdio, fprintf).
    class StatsReporter
    {
    public:
        StatsReporter(const Acquisition& acquisition, const RotatingCsvSink& sink, const std::string& logPath);
        ~StatsReporter();

        void run(const std::atomic<bool>& stop);

    private:
        void report(double seconds);

        const Acquisition& m_acquisition;
        const RotatingCsvSink& m_sink;
        FILE* m_log = nullptr;
    };
}
