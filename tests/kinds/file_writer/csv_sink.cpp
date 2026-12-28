// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "csv_sink.h"

#include <chrono>
#include <cstdio>

namespace files
{
    std::string CsvFormatter::format(const Record& record) const
    {
        char line[96];
        const int n = std::snprintf(line, sizeof(line), "%llu;%.6f;%d;%.4f\n",
            static_cast<unsigned long long>(record.sequence), record.timestamp, record.channel, record.value);
        return std::string(line, n);
    }

    std::string CsvFormatter::header() const
    {
        return "sequence;time;channel;value\n";
    }

    RotatingCsvSink::RotatingCsvSink(std::filesystem::path folder, size_t maxBytes, int maxFiles, const CsvFormatter& formatter)
        : m_folder(std::move(folder)), m_maxBytes(maxBytes), m_maxFiles(maxFiles), m_formatter(formatter)
    {
        std::filesystem::create_directories(m_folder);
        rotate();
    }

    void RotatingCsvSink::write(const Batch& batch)
    {
        for (const Record& record : batch)
        {
            const std::string line = m_formatter.format(record);
            m_file << line;
            m_bytes += line.size();
            m_total.fetch_add(line.size());
        }
        if (m_bytes >= m_maxBytes)
            rotate();
    }

    void RotatingCsvSink::flush()
    {
        m_file.flush();
    }

    void RotatingCsvSink::rotate()
    {
        if (m_file.is_open())
            m_file.close();
        m_index = (m_index + 1) % m_maxFiles;
        m_file.open(m_folder / ("data_" + std::to_string(m_index) + ".csv"), std::ios::trunc);
        m_file << m_formatter.header();
        m_bytes = 0;
    }

    Writer::Writer(kinds::WorkQueue<Batch>& input, RotatingCsvSink& sink) : m_input(input), m_sink(sink)
    {
    }

    void Writer::run()
    {
        auto lastFlush = std::chrono::steady_clock::now();
        while (auto batch = m_input.pop())
        {
            m_sink.write(*batch);
            if (std::chrono::steady_clock::now() - lastFlush > std::chrono::seconds(1))
            {
                m_sink.flush();
                lastFlush = std::chrono::steady_clock::now();
            }
        }
        m_sink.flush();
    }
}
