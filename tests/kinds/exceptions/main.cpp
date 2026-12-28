// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// exceptions: calls that never return but are left by an exception, every count known from the source, checked exactly and
// in order (check\exceptions.check, check\exceptions.expected). A call left this way has no return event: the calls after
// the catch must be counted where they are made, not below the function that threw.
//   cc_order_thread   1,000 orders: cc_accept > cc_validate; every 10th cc_reject throws two levels below (cc_validate >
//                     cc_reject), the catch calls cc_refund; cc_archive after it, either way
//   cc_deep_thread    300 times: thrown 12 levels down (cc_dive01 > ... > cc_dive12), a local object's destructor calls
//                     cc_release in level 6 on the way up; cc_surface after the catch
//   cc_again_thread   500 times: cc_outer catches what cc_inner throws, cc_note, throws it again; caught above, cc_done
//   cc_native_thread  400 times each: an access violation in cc_touch, caught by __except, a __finally with cc_unlock; a
//                     longjmp out of cc_jump_far over cc_jump_near
//   cc_start_lambda's thread: a lambda that calls cc_prepare once, then throws and catches itself 200 times (cc_mend)
//   cc_each           a template a lambda is given to, which throws every other of 100 times; cc_each catches it
//   cc_start_old's    a lambda that throws and catches itself, compiled as C++17 (blocks.cpp)
//   cc_two_thread     two catch blocks in one function, 200 times (blocks.cpp)
//   cc_after_thread   300 times: cc_after catches what cc_fails throws two levels down, then has cc_compare called by the C
//                     runtime's bsearch (no hooks there), deeper on the stack than the frames left behind
//                     (cc_after), or cc_below called below 4 KB of _alloca (cc_makes_room)
//   exceptions [--runtime <seconds>]

#include "work_queue.h"

#include <windows.h>

#include <malloc.h>

#include <csetjmp>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <stdexcept>
#include <thread>
#include <vector>

#pragma warning(disable : 4611) // setjmp and C++ objects: none here

thread_local volatile long long g_sink = 0;
HANDLE g_done; // set at the end: the threads wait for it, their counts stay

#define CC __declspec(noinline)

// ---- an exception two levels down, now and then
CC void cc_reject(int order)
{
    g_sink = g_sink + order;
    throw std::runtime_error("rejected");
}
CC void cc_validate(int order)
{
    g_sink = g_sink + 1;
    if (order % 10 == 0)
        cc_reject(order);
}
CC void cc_accept(int order)
{
    cc_validate(order);
    g_sink = g_sink + 1;
}
CC void cc_refund() { g_sink = g_sink + 2; }
CC void cc_archive() { g_sink = g_sink + 3; }

void cc_order_thread()
{
    for (int order = 0; order < 1000; ++order)
    {
        try
        {
            cc_accept(order);
        }
        catch (const std::runtime_error&)
        {
            cc_refund();
        }
        cc_archive();
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- from deep down, over a destructor
CC void cc_release() { g_sink = g_sink + 4; }
struct Held
{
    __forceinline ~Held() { cc_release(); }
};
CC void cc_dive12()
{
    g_sink = g_sink + 1;
    throw 12;
}
#define CC_DIVE(n, next) \
    CC void cc_dive##n() { next(); g_sink = g_sink + 1; }
CC_DIVE(11, cc_dive12)
CC_DIVE(10, cc_dive11)
CC_DIVE(09, cc_dive10)
CC_DIVE(08, cc_dive09)
CC_DIVE(07, cc_dive08)
CC void cc_dive06()
{
    Held held;
    cc_dive07();
    g_sink = g_sink + 1;
}
CC_DIVE(05, cc_dive06)
CC_DIVE(04, cc_dive05)
CC_DIVE(03, cc_dive04)
CC_DIVE(02, cc_dive03)
CC_DIVE(01, cc_dive02)
CC void cc_surface() { g_sink = g_sink + 5; }

void cc_deep_thread()
{
    for (int i = 0; i < 300; ++i)
    {
        try
        {
            cc_dive01();
        }
        catch (int)
        {
        }
        cc_surface();
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- caught, thrown again
CC void cc_inner(int i)
{
    g_sink = g_sink + i;
    throw std::logic_error("inner");
}
CC void cc_note() { g_sink = g_sink + 6; }
CC void cc_outer(int i)
{
    try
    {
        cc_inner(i);
    }
    catch (const std::logic_error&)
    {
        cc_note();
        throw;
    }
}
CC void cc_done() { g_sink = g_sink + 7; }

void cc_again_thread()
{
    for (int i = 0; i < 500; ++i)
    {
        try
        {
            cc_outer(i);
        }
        catch (const std::exception&)
        {
        }
        cc_done();
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- Windows' exceptions and longjmp
CC void cc_touch(volatile int* p) { *p = 1; }
CC void cc_unlock() { g_sink = g_sink + 8; }
CC void cc_guarded()
{
    __try
    {
        cc_touch(nullptr);
    }
    __finally
    {
        cc_unlock();
    }
}
CC void cc_caught() { g_sink = g_sink + 9; }
CC void cc_try_native()
{
    __try
    {
        cc_guarded();
    }
    __except (EXCEPTION_EXECUTE_HANDLER)
    {
        cc_caught();
    }
}

thread_local jmp_buf g_back;
CC void cc_jump_far() { longjmp(g_back, 1); }
CC void cc_jump_near()
{
    cc_jump_far();
    g_sink = g_sink + 1;
}
CC void cc_landed() { g_sink = g_sink + 10; }
CC void cc_try_jump()
{
    if (setjmp(g_back) == 0)
        cc_jump_near();
    else
        cc_landed();
}

void cc_native_thread()
{
    for (int i = 0; i < 400; ++i)
    {
        cc_try_native();
        cc_try_jump();
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- after the catch, called deeper on the stack than the frames left behind: by code without hooks, below an _alloca
CC void cc_fails(int i)
{
    g_sink = g_sink + i;
    throw i;
}
CC void cc_tries(int i)
{
    cc_fails(i);
    g_sink = g_sink + 1;
}
CC int cc_compare(const void* a, const void* b) { return *static_cast<const int*>(a) - *static_cast<const int*>(b); }
CC void cc_after(int i)
{
    try
    {
        cc_tries(i);
    }
    catch (int)
    {
    }
    const int one = i;
    g_sink = g_sink + (std::bsearch(&one, &one, 1, sizeof one, cc_compare) != nullptr);
}
CC void cc_below(int* room) { g_sink = g_sink + room[0]; }
CC void cc_makes_room(int i)
{
    try
    {
        cc_tries(i);
    }
    catch (int)
    {
    }
    int* room = static_cast<int*>(_alloca(4096));
    memset(room, i, 4096);
    cc_below(room);
}
void cc_after_thread()
{
    for (int i = 0; i < 300; ++i)
    {
        cc_after(i);
        cc_makes_room(i);
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- the thread's own function catches: a lambda, a template that is given a lambda
CC void cc_prepare() { g_sink = g_sink + 11; }
CC void cc_mend() { g_sink = g_sink + 12; }
std::thread cc_start_lambda()
{
    return std::thread([] {
        cc_prepare();
        for (int i = 0; i < 200; ++i)
        {
            try
            {
                throw i;
            }
            catch (int)
            {
                cc_mend();
            }
        }
        WaitForSingleObject(g_done, INFINITE);
    });
}

CC void cc_next() { g_sink = g_sink + 13; }
template <class Step>
CC void cc_each(Step step)
{
    for (int i = 0; i < 100; ++i)
    {
        try
        {
            step(i);
        }
        catch (int)
        {
            cc_mend();
        }
        cc_next();
    }
    WaitForSingleObject(g_done, INFINITE);
}
std::thread cc_start_each()
{
    return std::thread([] {
        cc_each([](int i) {
            g_sink = g_sink + i;
            if (i % 2)
                throw i;
        });
    });
}

std::thread cc_start_old(); // blocks.cpp
void cc_two_thread();

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    std::printf("exceptions: %.0f s\n", runtime);
    g_done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    std::vector<std::thread> threads;
    threads.emplace_back(cc_order_thread);
    threads.emplace_back(cc_deep_thread);
    threads.emplace_back(cc_again_thread);
    threads.emplace_back(cc_native_thread);
    threads.push_back(cc_start_lambda());
    threads.push_back(cc_start_each());
    threads.push_back(cc_start_old());
    threads.emplace_back(cc_two_thread);
    threads.emplace_back(cc_after_thread);
    Sleep(static_cast<DWORD>(runtime * 1000));
    SetEvent(g_done);
    for (auto& t : threads)
        t.join();
    std::printf("done\n");
    return 0;
}
