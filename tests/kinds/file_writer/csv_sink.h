// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "acquisition.h"

#include <atomic>
#include <filesystem>
#include <fstream>
#include <string>

namespace files
{
    // One record as a CSV line.
    class CsvFormatter
    {
    public:
        std::string format(const Record& record) const;
        std::string header() const;
    };

    // Writes CSV lines to data_0.csv, data_1.csv, ... in a folder: a new file every few MB, the
    // oldest one is overwritten after maxFiles files.
    class RotatingCsvSink
    {
    public:
        RotatingCsvSink(std::filesystem::path folder, size_t maxBytes, int maxFiles, const CsvFormatter& formatter);

        void write(const Batch& batch);
        void flush();
        uint64_t bytesWritten() const { return m_total.load(); }

    private:
        void rotate();

        std::filesystem::path m_folder;
        size_t m_maxBytes;
        int m_maxFiles;
        const CsvFormatter& m_formatter;
        std::ofstream m_file;
        size_t m_bytes = 0;
        int m_index = -1;
        std::atomic<uint64_t> m_total{ 0 };
    };

    // Takes batches from the queue and writes them; flushes once a second.
    class Writer
    {
    public:
        Writer(kinds::WorkQueue<Batch>& input, RotatingCsvSink& sink);

        void run();

    private:
        kinds::WorkQueue<Batch>& m_input;
        RotatingCsvSink& m_sink;
    };
}
