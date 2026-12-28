// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "recorder.h"

#include <chrono>

namespace plant::storage
{
    void CsvWriter::open()
    {
        wchar_t folder[MAX_PATH];
        GetTempPathW(MAX_PATH, folder);
        std::wstring path = std::wstring(folder) + L"plant_" + std::to_wstring(GetCurrentProcessId()) + L".csv";
        m_file = CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
    }

    void CsvWriter::write(const std::vector<std::string>& lines)
    {
        for (const auto& line : lines)
        {
            DWORD written = 0;
            WriteFile(m_file, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
        }
    }

    Recorder::Recorder(HANDLE alive) : m_alive(alive)
    {
        InitializeCriticalSection(&m_lock);
        InitializeConditionVariable(&m_ready);
    }

    void Recorder::start()
    {
        m_writer.open();
        m_thread = std::jthread([this](std::stop_token stop) { run(stop); });
    }

    void Recorder::append(double result)
    {
        char line[64];
        int n = std::snprintf(line, sizeof(line), "%llu;%.4f\n", GetTickCount64(), result);
        EnterCriticalSection(&m_lock);
        m_lines.emplace_back(line, static_cast<std::size_t>(n));
        LeaveCriticalSection(&m_lock);
        WakeConditionVariable(&m_ready);
    }

    void Recorder::run(std::stop_token stop)
    {
        std::vector<std::string> lines;
        while (!stop.stop_requested())
        {
            EnterCriticalSection(&m_lock);
            while (m_lines.empty() && !stop.stop_requested())
                SleepConditionVariableCS(&m_ready, &m_lock, 500);
            lines.swap(m_lines);
            LeaveCriticalSection(&m_lock);
            writeLines(lines);
            lines.clear();
            SetEvent(m_alive);
        }
    }

    void Recorder::writeLines(const std::vector<std::string>& lines)
    {
        m_writer.write(lines);
        unsigned before = m_written;
        m_written += static_cast<unsigned>(lines.size());
        if (before / 50 != m_written / 50)
            m_writer.flush();
        if (before / 100 != m_written / 100)
            TrySubmitThreadpoolCallback(compress, this, nullptr);
    }

    void CALLBACK Recorder::compress(PTP_CALLBACK_INSTANCE, void* self)
    {
        volatile unsigned checksum = 0;
        for (unsigned i = 0; i < 200000; ++i)
            checksum = checksum * 31 + i + static_cast<Recorder*>(self)->m_written;
    }

    Archive::Archive()
    {
        InitializeCriticalSection(&m_index);
        InitializeCriticalSection(&m_data);
    }

    void Archive::start()
    {
        m_archiver = std::jthread([this](std::stop_token stop) { archiverRun(stop); });
        m_compactor = std::jthread([this](std::stop_token stop) { compactorRun(stop); });
    }

    void Archive::archiverRun(std::stop_token stop)
    {
        for (unsigned n = 0; !stop.stop_requested(); ++n)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(200));
            appendRecord(n);
        }
    }

    void Archive::appendRecord(unsigned n)
    {
        bool inverted = g_options.lockInversionAfter > 0 && secondsSince(m_start) >= g_options.lockInversionAfter;
        EnterCriticalSection(&m_index);
        if (inverted)
            Sleep(300); // holds the index while the compactor takes the data
        EnterCriticalSection(&m_data);
        m_records += n % 3;
        LeaveCriticalSection(&m_data);
        LeaveCriticalSection(&m_index);
    }

    void Archive::compactorRun(std::stop_token stop)
    {
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
        for (unsigned n = 0; !stop.stop_requested(); ++n)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(200));
            compactRecords(n);
        }
    }

    void Catalog::start()
    {
        m_indexer = std::jthread([this](std::stop_token stop) { indexerRun(stop); });
        m_cleaner = std::jthread([this](std::stop_token stop) { cleanerRun(stop); });
    }

    void Catalog::indexerRun(std::stop_token stop)
    {
        for (unsigned n = 0; !stop.stop_requested(); ++n)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(200));
            indexEntry(n);
        }
    }

    void Catalog::indexEntry(unsigned n)
    {
        bool inverted = g_options.mutexInversionAfter > 0 && secondsSince(m_start) >= g_options.mutexInversionAfter;
        std::lock_guard catalog(m_catalog);
        if (inverted)
            Sleep(300); // holds the catalog while the cleaner takes the tags
        std::lock_guard tags(m_tags);
        m_entries += n % 5;
    }

    void Catalog::cleanerRun(std::stop_token stop)
    {
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
        for (unsigned n = 0; !stop.stop_requested(); ++n)
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(200));
            cleanTags(n);
        }
    }

    void Catalog::cleanTags(unsigned n)
    {
        // The bug, when asked for: the other order than indexEntry.
        bool inverted = g_options.mutexInversionAfter > 0 && secondsSince(m_start) >= g_options.mutexInversionAfter;
        std::mutex& first = inverted ? m_tags : m_catalog;
        std::mutex& second = inverted ? m_catalog : m_tags;
        std::lock_guard a(first);
        std::lock_guard b(second);
        if (m_entries > 2000 + n)
            m_entries = 0;
    }

    void Archive::compactRecords(unsigned n)
    {
        // The bug, when asked for: the other order than appendRecord (taking them in opposite order
        // deadlocks sooner or later anyway, whatever the timing: not by default).
        bool inverted = g_options.lockInversionAfter > 0 && secondsSince(m_start) >= g_options.lockInversionAfter;
        CRITICAL_SECTION* first = inverted ? &m_data : &m_index;
        CRITICAL_SECTION* second = inverted ? &m_index : &m_data;
        EnterCriticalSection(first);
        EnterCriticalSection(second);
        if (m_records > 1000 + n)
            m_records /= 2;
        LeaveCriticalSection(second);
        LeaveCriticalSection(first);
    }
}
