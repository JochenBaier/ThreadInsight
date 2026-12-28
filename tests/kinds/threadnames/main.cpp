// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// threadnames: what threads and functions are called, every count known from the source (check\threadnames.check):
//   cc_start_turns' thread   a lambda whose two functions overtake each other (100 reads, 150 writes, 200 reads): it keeps
//                            the name of the first, and all its counts
//   cc_start_logged's thread a lambda that logs two lines and then loops: named after the loop's function (cc_run_batch),
//                            with all its counts; two threads of it, the log's name is gone
//   main::cc_Baker::run      a thread that runs a method of a class in main: not the main thread
//   cc_Office::open::Desk    one in a method of a class in an anonymous namespace: in no namespace itself
//   cc_copies_thread         two instances of a template with two catch blocks each, two catch blocks on one line, one in a
//                            conversion to a class, two methods of a class in a function, a header's function with a
//                            copy in each file
//   cc_old_thread            lambdas compiled as C++17 (old.cpp); cc_names_thread, cc_ThreadProc: names.cpp; cc_quiet: a thread without recorded calls
//   threadnames [--runtime <seconds>] [--second-after <seconds>]   the second cc_ThreadProc, 3 s after the first one
// Catch blocks are named by their lines: a line added above one changes check\threadnames.expected.

#include "shared.h"
#include "work_queue.h"

#include <windows.h>

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <thread>
#include <vector>

#define CC __declspec(noinline)

HANDLE g_done; // set at the end: the threads wait for it, their counts stay
thread_local volatile long long g_sink = 0;

CC void cc_note(int i) { g_sink = g_sink + i; }

template <class T>
CC void cc_weigh(T scale, int i)
{
    try
    {
        if (i % 2)
            throw 1;
        throw scale * 0.5;
    }
    catch (int)
    {
        cc_note(i);
    }
    catch (double)
    {
        cc_note(i);
    }
}

CC void cc_one_line(int i)
{
    try { if (i % 2) throw 1; throw 0.5; } catch (int) { cc_note(i); } catch (double) { cc_note(i); }
}

namespace cc_units
{
    struct Weight { int grams[8]; };
}
struct cc_Scale
{
    CC operator cc_units::Weight()
    {
        try
        {
            throw 1;
        }
        catch (int)
        {
            cc_note(1);
        }
        return {};
    }
};

CC void cc_shelf()
{
    struct Tray
    {
        CC void fill() { cc_note(1); }
        CC void clear() { cc_note(2); }
    };
    Tray tray;
    tray.fill();
    tray.clear();
}

void cc_copies_thread()
{
    cc_Scale scale;
    for (int i = 0; i < 50; ++i)
    {
        cc_weigh<int>(1, i);
        cc_weigh<float>(1.0f, i);
        cc_one_line(i);
        const cc_units::Weight weight = scale;
        cc_note(weight.grams[0]);
        cc_shelf();
        cc_header(i);
    }
    WaitForSingleObject(g_done, INFINITE);
}

CC void cc_read_part() { cc_note(1); }
CC void cc_write_part() { cc_note(2); }
std::thread cc_start_turns()
{
    return std::thread([] {
        for (int i = 0; i < 100; ++i, Sleep(10))
            cc_read_part();
        for (int i = 0; i < 150; ++i, Sleep(10))
            cc_write_part();
        for (int i = 0; i < 200; ++i, Sleep(10))
            cc_read_part();
        WaitForSingleObject(g_done, INFINITE);
    });
}

CC void cc_add_text(int i) { g_sink = g_sink + i; }
CC void cc_log_line() { cc_add_text(1); cc_add_text(2); cc_add_text(3); }
CC void cc_connect_all() { Sleep(500); }
CC void cc_run_batch() { cc_add_text(1); cc_add_text(2); }
std::thread cc_start_logged()
{
    return std::thread([] {
        cc_log_line();
        cc_connect_all();
        cc_log_line();
        Sleep(500); // the page is updated here: named cc_log_line so far
        for (int i = 0; i < 500; ++i, Sleep(5))
            cc_run_batch();
        WaitForSingleObject(g_done, INFINITE);
    });
}

namespace
{
    struct cc_Office
    {
        CC std::thread open()
        {
            struct Desk
            {
                CC static void work()
                {
                    for (int i = 0; i < 70; ++i)
                        cc_note(i);
                    WaitForSingleObject(g_done, INFINITE);
                }
            };
            return std::thread(Desk::work);
        }
    };
}

// names.cpp has one of that name too: this one is renamed when that is called.
CC static void pinch() { g_sink = g_sink + 1; }
CC static void stir() { pinch(); }

// Runs before the other cc_ThreadProc is there, and after.
static DWORD WINAPI cc_ThreadProc(void*)
{
    stir();
    for (int i = 0; i < 400; ++i, Sleep(10))
        cc_note(i);
    WaitForSingleObject(g_done, INFINITE);
    return 0;
}

void cc_old_thread(); // old.cpp
void cc_names_thread(); // names.cpp
HANDLE cc_start_second();

int main(int argc, char** argv)
{
    struct cc_Baker
    {
        static void run()
        {
            for (int i = 0; i < 60; ++i)
                cc_note(i);
            WaitForSingleObject(g_done, INFINITE);
        }
    };
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    std::printf("threadnames: %.0f s\n", runtime);
    g_done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    std::vector<std::thread> threads;
    threads.push_back(cc_start_turns());
    threads.push_back(cc_start_logged());
    threads.push_back(cc_start_logged());
    threads.emplace_back(cc_Baker::run);
    threads.push_back(cc_Office().open());
    threads.emplace_back(cc_copies_thread);
    threads.emplace_back(cc_old_thread);
    threads.emplace_back(cc_names_thread);
    const HANDLE first = CreateThread(nullptr, 0, cc_ThreadProc, nullptr, 0, nullptr);
    const HANDLE quiet = CreateThread(nullptr, 0, reinterpret_cast<LPTHREAD_START_ROUTINE>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "Sleep")),
        reinterpret_cast<void*>(static_cast<ULONG_PTR>(INFINITE)), 0, nullptr);
    SetThreadDescription(quiet, L"cc_quiet");
    int second_after = 3;
    for (int i = 1; i + 1 < argc; ++i)
        if (std::strcmp(argv[i], "--second-after") == 0)
            second_after = std::atoi(argv[i + 1]);
    Sleep(second_after * 1000);
    const HANDLE second = cc_start_second();
    Sleep(static_cast<DWORD>(runtime * 1000) - second_after * 1000);
    SetEvent(g_done);
    for (auto& t : threads)
        t.join();
    WaitForSingleObject(first, INFINITE);
    WaitForSingleObject(second, INFINITE);
    std::printf("done\n");
    return 0;
}
