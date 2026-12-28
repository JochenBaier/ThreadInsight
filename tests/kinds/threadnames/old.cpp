// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// threadnames, the part compiled as most C++17 programs are (/std:c++17 /Zc:lambda-, CMakeLists.txt): a lambda is named by
// its line there. A line added above one changes check\threadnames.expected.

#include "shared.h"

#include <windows.h>
#include <thread>
#define CC __declspec(noinline)

extern HANDLE g_done;

// Its last } is on a line with code: its entry too. The catch block is named by the lambda's line all the same.
CC void cc_closing()
{
    auto pour = [](int i) {
        try {
            cc_note(i);
            throw i;
        } catch (int) { cc_note(1); } };
    pour(1);
}

CC void cc_pair()
{
    auto left = [] { cc_note(1); }; auto right = [] { cc_note(2); cc_note(3); };
    left();
    right();
}

CC void cc_above() { cc_note(4); }
auto g_lambda = [] { cc_note(5); }; // in no function: not cc_above's

// One a global object is made with: the initializer's.
CC int made_by(int (*make)(int)) { return make(1); }
int g_made = made_by([](int i) { return i + 1; });

// In functions of an anonymous namespace: named after them all the same, also a thread (each was just "lambda").
namespace
{
    struct cc_Boiler
    {
        CC void heat()
        {
            auto stir = [] { cc_note(6); };
            stir();
        }
    };

    CC void cc_serve()
    {
        auto plate = [] { cc_note(7); };
        plate();
    }

    CC std::thread cc_start_side()
    {
        return std::thread([] { WaitForSingleObject(g_done, INFINITE); }); // calls no function of the program: its own name
    }

    int g_side = made_by([](int i) { return i + 2; }); // the initializer's, as g_made's
}

// One between two functions of one name: neither's.
void cc_twice(int) { cc_note(10); }
auto g_twice = [] { SetLastError(0); };
void cc_twice(double) { cc_note(11); }

void cc_old_thread()
{
    cc_Boiler boiler;
    for (int i = 0; i < 50; ++i)
    {
        cc_closing();
        cc_pair();
        cc_above();
        g_lambda();
        g_twice();
        cc_header(i);
        boiler.heat();
        cc_serve();
    }
    std::thread side = cc_start_side();
    WaitForSingleObject(g_done, INFINITE);
    side.join();
}
