// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// manyfiles: more open files than the runtime's handle table has places (1,024): each I/O call asked Windows for its
// file's name again (35 us instead of 4 a WriteFile). The program compares the time of a write with 100 and
// with 3,000 files open and says by the function it calls: writes_as_fast or writes_slower (over 4 times).
//   --runtime S  seconds to run (default 3600)

#include "work_queue.h"

#include <windows.h>

#include <algorithm>
#include <cstdio>
#include <vector>

namespace
{
    std::vector<HANDLE> g_files;

    void open_files(const wchar_t* folder, size_t count)
    {
        wchar_t name[MAX_PATH];
        while (g_files.size() < count)
        {
            swprintf_s(name, L"%s\\page%zu.manyfiles", folder, g_files.size());
            HANDLE h = CreateFileW(name, GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
            if (h == INVALID_HANDLE_VALUE)
                break;
            g_files.push_back(h);
        }
    }

    // Microseconds a write, the best of five rounds (the first rounds name the files).
    double write_all()
    {
        double best = 1e9;
        for (int round = 0; round < 5; ++round)
        {
            LARGE_INTEGER from, to, perSecond;
            QueryPerformanceFrequency(&perSecond);
            QueryPerformanceCounter(&from);
            const int writes = 6'000;
            for (int i = 0; i < writes; ++i)
            {
                OVERLAPPED at = {};
                DWORD written;
                WriteFile(g_files[i % g_files.size()], "0123456789abcdef", 16, &written, &at);
            }
            QueryPerformanceCounter(&to);
            best = std::min(best, double(to.QuadPart - from.QuadPart) / perSecond.QuadPart / writes * 1e6);
        }
        return best;
    }

    void writes_as_fast() { std::puts("manyfiles: as fast"); }
    void writes_slower() { std::puts("manyfiles: slower"); }
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    wchar_t temp[MAX_PATH], folder[MAX_PATH];
    GetTempPathW(MAX_PATH, temp);
    swprintf_s(folder, L"%smanyfiles_%lu", temp, GetCurrentProcessId());
    CreateDirectoryW(folder, nullptr);
    open_files(folder, 100);
    const double few = write_all();
    open_files(folder, 3'000);
    const double many = write_all();
    std::printf("manyfiles: %.2f us a write with 100 files, %.2f us with %zu\n", few, many, g_files.size());
    many < 4 * few ? writes_as_fast() : writes_slower();
    for (HANDLE h : g_files)
        CloseHandle(h); // (deletes them)
    RemoveDirectoryW(folder);
    Sleep(static_cast<DWORD>(runtime * 1000));
}
