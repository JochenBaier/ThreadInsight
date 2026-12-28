// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "../common.h"

#include <mutex>
#include <stop_token>
#include <string>
#include <thread>
#include <vector>

namespace plant::storage
{
    // Writes lines to a CSV file (WriteFile, FlushFileBuffers); deleted when the program ends.
    class CsvWriter
    {
    public:
        void open();
        void write(const std::vector<std::string>& lines);
        void flush() { FlushFileBuffers(m_file); }

    private:
        HANDLE m_file = INVALID_HANDLE_VALUE;
    };

    // Results to the file: a CRITICAL_SECTION and a CONDITION_VARIABLE (SleepConditionVariableCS,
    // WakeConditionVariable). Every 100 lines a compression runs on the thread pool
    // (TrySubmitThreadpoolCallback).
    class Recorder
    {
    public:
        explicit Recorder(HANDLE alive);
        void start();
        void append(double result);

    private:
        void run(std::stop_token stop);
        void writeLines(const std::vector<std::string>& lines);
        static void CALLBACK compress(PTP_CALLBACK_INSTANCE, void* self);

        CRITICAL_SECTION m_lock;
        CONDITION_VARIABLE m_ready;
        std::vector<std::string> m_lines;
        CsvWriter m_writer;
        HANDLE m_alive;
        unsigned m_written = 0;
        std::jthread m_thread;
    };

    // Two threads that use the archive's index and data, each under its own CRITICAL_SECTION, both
    // index then data. With --lock-inversion-after <s> the compactor takes them the other way round
    // and the archiver holds the index longer: both wait for each other for good (a deadlock).
    class Archive
    {
    public:
        Archive();
        void start();

    private:
        void archiverRun(std::stop_token stop);
        void compactorRun(std::stop_token stop);
        void appendRecord(unsigned n);
        void compactRecords(unsigned n);

        CRITICAL_SECTION m_index, m_data;
        unsigned m_records = 0;
        ULONGLONG m_start = GetTickCount64();
        std::jthread m_archiver, m_compactor;
    };

    // The same with two std::mutex (SRW locks inside the C++ runtime), catalog then tags; with
    // --mutex-inversion-after <s> the cleaner takes them the other way round.
    class Catalog
    {
    public:
        void start();

    private:
        void indexerRun(std::stop_token stop);
        void cleanerRun(std::stop_token stop);
        void indexEntry(unsigned n);
        void cleanTags(unsigned n);

        std::mutex m_catalog, m_tags;
        unsigned m_entries = 0;
        ULONGLONG m_start = GetTickCount64();
        std::jthread m_indexer, m_cleaner;
    };
}
