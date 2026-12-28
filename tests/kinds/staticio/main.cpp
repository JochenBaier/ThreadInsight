// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// staticio: a small program with global objects that do file I/O before and after main, and two
// threads that read and write files while it runs (the endpoints of their boxes).
//
// Before main: the settings read from staticio.ini (written with defaults if it is not there), a
// catalog read from catalog.csv with std::ifstream, an audit log opened (its file kept open).
// While main runs: a recorder thread writes a line to the audit log every 200 ms, an importer
// thread reads the catalog again every second. After main: the audit log's destructor writes a
// summary and closes the file, the settings' destructor saves them. Stops after --runtime <s>.

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <map>
#include <string>
#include <thread>

namespace staticio
{
    std::wstring nextToProgram(const wchar_t* name)
    {
        wchar_t path[MAX_PATH];
        GetModuleFileNameW(nullptr, path, MAX_PATH);
        std::wstring file(path);
        return file.substr(0, file.find_last_of(L'\\') + 1) + name;
    }

    // The settings: read with CreateFileW / ReadFile before main, saved again after it.
    class Settings
    {
    public:
        Settings() { load(); }
        ~Settings() { save(); }
        int intervalMs() const { return m_interval; }

    private:
        void load()
        {
            HANDLE h = CreateFileW(nextToProgram(L"staticio.ini").c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr);
            if (h == INVALID_HANDLE_VALUE)
            {
                save(); // the defaults
                return;
            }
            char text[256] = {};
            DWORD read = 0;
            ReadFile(h, text, sizeof(text) - 1, &read, nullptr);
            CloseHandle(h);
            if (const char* at = std::strstr(text, "interval="))
                m_interval = std::atoi(at + 9);
        }

        void save() const
        {
            HANDLE h = CreateFileW(nextToProgram(L"staticio.ini").c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
            if (h == INVALID_HANDLE_VALUE)
                return;
            std::string text = "interval=" + std::to_string(m_interval) + "\n";
            DWORD written = 0;
            WriteFile(h, text.data(), static_cast<DWORD>(text.size()), &written, nullptr);
            CloseHandle(h);
        }

        int m_interval = 200;
    };

    Settings g_settings;

    // A catalog of parts: catalog.csv read with std::ifstream (written first if it is not there).
    std::map<std::string, double> loadCatalog()
    {
        std::wstring file = nextToProgram(L"catalog.csv");
        std::ifstream in(file);
        if (!in)
        {
            std::ofstream out(file);
            out << "bolt;0.12\nnut;0.05\nwasher;0.02\nbracket;1.40\nhinge;2.75\n";
            out.close();
            in.open(file);
        }
        std::map<std::string, double> parts;
        std::string line;
        while (std::getline(in, line))
            if (auto semi = line.find(';'); semi != std::string::npos)
                parts[line.substr(0, semi)] = std::stod(line.substr(semi + 1));
        return parts;
    }

    const std::map<std::string, double> g_catalog = loadCatalog();

    // The audit log: its file opened before main and kept open; lines written while it runs, a
    // summary written and the file closed after main.
    class AuditLog
    {
    public:
        AuditLog()
        {
            m_file = CreateFileW(nextToProgram(L"audit.log").c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, 0, nullptr);
            write("started\n");
        }

        ~AuditLog()
        {
            write("lines: " + std::to_string(m_lines.load()) + "\nended\n");
            CloseHandle(m_file);
        }

        void add(const std::string& line)
        {
            ++m_lines;
            write(line + "\n");
        }

    private:
        void write(const std::string& text)
        {
            DWORD written = 0;
            WriteFile(m_file, text.data(), static_cast<DWORD>(text.size()), &written, nullptr);
        }

        HANDLE m_file = INVALID_HANDLE_VALUE;
        std::atomic<long> m_lines{ 0 };
    };

    AuditLog g_audit;

    // Writes a line to the audit log at the settings' interval.
    class Recorder
    {
    public:
        void run(const std::atomic<bool>& stop)
        {
            for (int n = 0; !stop; n++)
            {
                g_audit.add(formatLine(n));
                std::this_thread::sleep_for(std::chrono::milliseconds(g_settings.intervalMs()));
            }
        }

    private:
        std::string formatLine(int n) { return "sample " + std::to_string(n) + ": " + std::to_string(GetTickCount64()); }
    };

    // Reads the catalog again every second (as a check that it did not change).
    class Importer
    {
    public:
        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                size_t parts = loadCatalog().size();
                if (parts != g_catalog.size())
                    g_audit.add("catalog changed: " + std::to_string(parts) + " parts");
                std::this_thread::sleep_for(std::chrono::seconds(1));
            }
        }
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 600);
    std::printf("staticio: %zu parts, interval %d ms, %.0f s\n", staticio::g_catalog.size(), staticio::g_settings.intervalMs(), runtime);
    std::atomic<bool> stop{ false };
    staticio::Recorder recorder;
    staticio::Importer importer;
    std::thread recorderThread([&] { recorder.run(stop); });
    std::thread importerThread([&] { importer.run(stop); });
    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    recorderThread.join();
    importerThread.join();
    return 0;
}
