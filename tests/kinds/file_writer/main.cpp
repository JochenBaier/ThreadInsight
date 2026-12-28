// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// file_writer: writes a lot to files. Acquisition samples 64 sensor channels every 5 ms, a writer
// thread formats them as CSV and writes rotating files with std::ofstream, and a stats thread logs
// with fprintf and to the console.

#include "acquisition.h"
#include "csv_sink.h"
#include "stats.h"

#include <chrono>
#include <cstdio>
#include <thread>

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    std::printf("file_writer: %.0f s, writing to data\\\n", runtime);

    files::SensorSimulator sensors(64);
    kinds::WorkQueue<files::Batch> batches;
    files::Acquisition acquisition(sensors, 64, batches);
    files::CsvFormatter formatter;
    files::RotatingCsvSink sink("data", 4 * 1024 * 1024, 5, formatter);
    files::Writer writer(batches, sink);
    files::StatsReporter stats(acquisition, sink, "stats.log");
    std::atomic<bool> stop{ false };

    std::thread acquisitionThread([&] { acquisition.run(stop); });
    std::thread writerThread([&] { writer.run(); });
    std::thread statsThread([&] { stats.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    acquisitionThread.join();
    writerThread.join();
    statsThread.join();
    return 0;
}
