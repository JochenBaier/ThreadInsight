// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// threadnames: functions the compiler names in its own way (cc_names_thread): coroutines, a template's conversion to any
// type, a function of an unnamed namespace in another, a global object's initializer, two overloads a macro writes on one
// line; and a second cc_ThreadProc, started when main.cpp's has run for a while: both are told apart then, the first one
// keeps its calls. A line added above a catch block changes check\threadnames.expected.

#include "shared.h"

#include <windows.h>

#include <coroutine>
#include <string>

#define CC __declspec(noinline)

extern HANDLE g_done;

CC std::string make_title() { return "threadnames"; }
std::string g_title = make_title();

struct cc_Steps
{
    struct promise_type
    {
        cc_Steps get_return_object() { return { std::coroutine_handle<promise_type>::from_promise(*this) }; }
        std::suspend_always initial_suspend() { return {}; }
        std::suspend_always final_suspend() noexcept { return {}; }
        void return_void() {}
        void unhandled_exception() {}
    };
    std::coroutine_handle<promise_type> handle;
};
CC cc_Steps cc_count(int n)
{
    for (int i = 0; i < n; ++i)
    {
        cc_note(i);
        co_await std::suspend_always{};
    }
}
struct cc_Kettle
{
    CC cc_Steps boil(int n)
    {
        for (int i = 0; i < n; ++i)
        {
            cc_note(i);
            co_await std::suspend_always{};
        }
    }
};
CC void cc_drive(cc_Steps steps)
{
    while (!steps.handle.done())
        steps.handle.resume();
    steps.handle.destroy();
}

template <class T>
struct cc_Box
{
    T value{};
};
struct cc_Any
{
    template <class T>
    CC operator T()
    {
        cc_note(1);
        return T{};
    }
};

namespace
{
    namespace
    {
        CC void cc_hidden() { cc_note(1); }
    }
}

#define CC_CATCHES(T) \
    CC void cc_catches(T value) { try { throw value; } catch (T) { cc_note(1); } }
CC_CATCHES(int) CC_CATCHES(double)

void cc_names_thread()
{
    cc_Kettle kettle;
    cc_Any any;
    for (int i = 0; i < 50; ++i)
    {
        cc_drive(cc_count(3));
        cc_drive(kettle.boil(2));
        const int number = any;
        const cc_Box<int> box = any;
        cc_note(number + box.value);
        cc_hidden();
        cc_catches(1);
        cc_catches(0.5);
    }
    WaitForSingleObject(g_done, INFINITE);
}

static thread_local volatile int s_stirred = 0;
CC static void stir() { s_stirred = s_stirred + 1; } // main.cpp has one of that name too

static DWORD WINAPI cc_ThreadProc(void*)
{
    stir();
    for (int i = 0; i < 200; ++i, Sleep(5))
        cc_note(i);
    WaitForSingleObject(g_done, INFINITE);
    return 0;
}
HANDLE cc_start_second() { return CreateThread(nullptr, 0, cc_ThreadProc, nullptr, 0, nullptr); }
