// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// callcounts: every call count known from the source, checked exactly (check\callcounts.check and
// check\callcounts.expected: each cc_ function on each path, per kind, summed over the kind's threads).
// The work is over after a few seconds; the threads then wait until the end, so the counts stay as they are.
//   main            cc_setup x1 > cc_config x5
//   cc_chain_thread 4 threads: 1,000 passes through 40 levels (deeper than the events are recorded), each level
//                   10 also calls cc_side twice, the last level cc_leaf three times
//   cc_recurse_thread 2 threads: 200 times cc_descend 60 levels deep (recursion), cc_bottom at the bottom
//   cc_shared_thread 3 threads: one callee (cc_util) from three callers, 7, 11 and 13 times per call of each
//   cc_hot_thread   1 thread: cc_spin 2,000,000 times from cc_burn (muted), 10 times from each of two cc_warm calls
//   cc_ended_thread 8 threads one after the other, each 1,000 cc_job x 4 cc_step, then it ends
//   cc_mill_thread  4 threads at once: 1,000 cc_mill_a x 10 cc_mill_b x (25 cc_mill_c + 5 cc_mill_d) each, so
//                   cc_mill_c 1,000,000 times in all, three levels down
// Threads that hand work to each other (which thread does which item varies; each kind's sum does not):
//   cc_ping_thread / cc_pong_thread  4 pairs, 5,000 rounds each, strictly in turn with two auto-reset events
//                   (SetEvent, WaitForSingleObject): ping cc_serve > 5 cc_pack, pong cc_answer > 5 cc_unpack > 2 cc_verify
//   cc_dispatch_thread / cc_worker_thread  1 dispatcher, 6 workers: 24 batches of 1,000 tasks through a queue (a
//                   critical section and a semaphore); the worker that finishes a batch's last task sets an event
//                   the dispatcher waits for; then 6 stop items. Even tasks 2 cc_task_fast, odd ones cc_task_slow > 3 parts
//   cc_ring_thread  5 threads pass a token around a ring of auto-reset events, 4,000 laps: cc_hop > 3 cc_stamp per hop
//   cc_coord_thread / cc_helper_thread  fan out and in, 500 rounds: the coordinator sets 6 events, the helpers each
//                   do cc_part (cc_part_mix x4 under a shared mutex) and set their own event, the coordinator waits for all
//                   (WaitForMultipleObjects), then cc_merge > 6 cc_merge_add
//   callcounts [--runtime <seconds>]

#include "work_queue.h"

#include <windows.h>

#include <cstdio>
#include <thread>
#include <vector>

// Per thread: a shared sink was a data race (and contention between the threads).
thread_local volatile long long g_sink = 0;
HANDLE g_done; // set at the end: the threads wait for it, their counts stay

// ---- main
__declspec(noinline) void cc_config(int i) { g_sink = g_sink + i; }

__declspec(noinline) void cc_setup()
{
    for (int i = 0; i < 5; ++i)
        cc_config(i);
}

// ---- chain: 40 levels, each a function of its own
__declspec(noinline) void cc_leaf() { g_sink = g_sink + 1; }
__declspec(noinline) void cc_side() { g_sink = g_sink + 2; }

#define CC_LEVEL(n, next) \
    __declspec(noinline) void cc_level##n() { next; g_sink = g_sink + 1; }
__declspec(noinline) void cc_level40()
{
    for (int i = 0; i < 3; ++i)
        cc_leaf();
}
CC_LEVEL(39, cc_level40())
CC_LEVEL(38, cc_level39())
CC_LEVEL(37, cc_level38())
CC_LEVEL(36, cc_level37())
CC_LEVEL(35, cc_level36())
CC_LEVEL(34, cc_level35())
CC_LEVEL(33, cc_level34())
CC_LEVEL(32, cc_level33())
CC_LEVEL(31, cc_level32())
CC_LEVEL(30, cc_level31())
CC_LEVEL(29, cc_level30())
CC_LEVEL(28, cc_level29())
CC_LEVEL(27, cc_level28())
CC_LEVEL(26, cc_level27())
CC_LEVEL(25, cc_level26())
CC_LEVEL(24, cc_level25())
CC_LEVEL(23, cc_level24())
CC_LEVEL(22, cc_level23())
CC_LEVEL(21, cc_level22())
CC_LEVEL(20, cc_level21())
CC_LEVEL(19, cc_level20())
CC_LEVEL(18, cc_level19())
CC_LEVEL(17, cc_level18())
CC_LEVEL(16, cc_level17())
CC_LEVEL(15, cc_level16())
CC_LEVEL(14, cc_level15())
CC_LEVEL(13, cc_level14())
CC_LEVEL(12, cc_level13())
CC_LEVEL(11, cc_level12())
CC_LEVEL(10, { cc_level11(); cc_side(); cc_side(); })
CC_LEVEL(09, cc_level10())
CC_LEVEL(08, cc_level09())
CC_LEVEL(07, cc_level08())
CC_LEVEL(06, cc_level07())
CC_LEVEL(05, cc_level06())
CC_LEVEL(04, cc_level05())
CC_LEVEL(03, cc_level04())
CC_LEVEL(02, cc_level03())
CC_LEVEL(01, cc_level02())

__declspec(noinline) void cc_chain_thread()
{
    for (int round = 0; round < 10; ++round)
    {
        for (int pass = 0; pass < 100; ++pass)
            cc_level01();
        Sleep(20);
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- recursion: one function 60 levels deep in itself
__declspec(noinline) void cc_bottom() { g_sink = g_sink + 3; }

__declspec(noinline) void cc_descend(int levels)
{
    if (levels > 1)
        cc_descend(levels - 1);
    else
        cc_bottom();
}

__declspec(noinline) void cc_recurse_thread()
{
    for (int round = 0; round < 10; ++round)
    {
        for (int pass = 0; pass < 20; ++pass)
            cc_descend(60);
        Sleep(20);
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- one callee, three callers
__declspec(noinline) void cc_util(int i) { g_sink = g_sink + i; }

__declspec(noinline) void cc_alpha()
{
    for (int i = 0; i < 7; ++i)
        cc_util(i);
}

__declspec(noinline) void cc_beta()
{
    for (int i = 0; i < 11; ++i)
        cc_util(i);
}

__declspec(noinline) void cc_gamma()
{
    for (int i = 0; i < 13; ++i)
        cc_util(i);
}

__declspec(noinline) void cc_shared_thread()
{
    for (int round = 0; round < 10; ++round)
    {
        for (int pass = 0; pass < 50; ++pass)
        {
            cc_alpha();
            cc_beta();
            cc_gamma();
        }
        Sleep(20);
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- hot: muted while it bursts
__declspec(noinline) void cc_spin(int i) { g_sink = g_sink + i; }

__declspec(noinline) void cc_warm()
{
    for (int i = 0; i < 10; ++i)
        cc_spin(i);
}

__declspec(noinline) void cc_burn()
{
    for (int i = 0; i < 2000000; ++i)
        cc_spin(i);
}

__declspec(noinline) void cc_hot_thread()
{
    cc_warm();
    Sleep(50);
    cc_burn();
    Sleep(50);
    cc_warm();
    WaitForSingleObject(g_done, INFINITE);
}

// ---- threads that end
__declspec(noinline) void cc_step(int i) { g_sink = g_sink + i; }

__declspec(noinline) void cc_job()
{
    for (int i = 0; i < 4; ++i)
        cc_step(i);
}

__declspec(noinline) void cc_ended_thread()
{
    for (int i = 0; i < 1000; ++i)
        cc_job();
}

// ---- a million calls, nested, from four threads at the same time
__declspec(noinline) void cc_mill_c(int i) { g_sink = g_sink + i; }
__declspec(noinline) void cc_mill_d(int i) { g_sink = g_sink - i; }

__declspec(noinline) void cc_mill_b()
{
    for (int i = 0; i < 25; ++i)
        cc_mill_c(i);
    for (int i = 0; i < 5; ++i)
        cc_mill_d(i);
}

__declspec(noinline) void cc_mill_a()
{
    for (int i = 0; i < 10; ++i)
        cc_mill_b();
}

HANDLE g_mill_go; // set once all four threads exist: they run at the same time

__declspec(noinline) void cc_mill_thread()
{
    WaitForSingleObject(g_mill_go, INFINITE);
    for (int i = 0; i < 1000; ++i)
        cc_mill_a();
    WaitForSingleObject(g_done, INFINITE);
}

// ---- ping-pong: two threads strictly in turn, 4 pairs
constexpr int kPingRounds = 5000;
__declspec(noinline) void cc_pack(int i) { g_sink = g_sink + i; }
__declspec(noinline) void cc_serve()
{
    for (int i = 0; i < 5; ++i)
        cc_pack(i);
}
__declspec(noinline) void cc_verify(int i) { g_sink = g_sink ^ i; }
__declspec(noinline) void cc_unpack(int i)
{
    for (int j = 0; j < 2; ++j)
        cc_verify(i + j);
}
__declspec(noinline) void cc_answer()
{
    for (int i = 0; i < 5; ++i)
        cc_unpack(i);
}

struct PingPair
{
    HANDLE ping = CreateEventW(nullptr, FALSE, FALSE, nullptr); // ping's turn
    HANDLE pong = CreateEventW(nullptr, FALSE, FALSE, nullptr); // pong's turn
};

__declspec(noinline) void cc_ping_thread(PingPair* pair)
{
    for (int round = 0; round < kPingRounds; ++round)
    {
        cc_serve();
        SetEvent(pair->pong);
        WaitForSingleObject(pair->ping, INFINITE);
    }
    WaitForSingleObject(g_done, INFINITE);
}

__declspec(noinline) void cc_pong_thread(PingPair* pair)
{
    for (int round = 0; round < kPingRounds; ++round)
    {
        WaitForSingleObject(pair->pong, INFINITE);
        cc_answer();
        SetEvent(pair->ping);
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- dispatcher and worker pool: a queue, a semaphore, an event per batch
constexpr int kBatches = 24, kBatchSize = 1000, kWorkers = 6;
CRITICAL_SECTION g_queue_lock;
std::vector<int> g_queue; // tasks; -1: stop
HANDLE g_queue_items;     // semaphore: one count per item in the queue
HANDLE g_batch_done;      // auto-reset: the last task of a batch is done
volatile long g_batch_count = 0;

__declspec(noinline) void cc_enqueue(int task)
{
    EnterCriticalSection(&g_queue_lock);
    g_queue.push_back(task);
    LeaveCriticalSection(&g_queue_lock);
    ReleaseSemaphore(g_queue_items, 1, nullptr);
}

__declspec(noinline) void cc_enqueue_stop()
{
    EnterCriticalSection(&g_queue_lock);
    g_queue.push_back(-1);
    LeaveCriticalSection(&g_queue_lock);
    ReleaseSemaphore(g_queue_items, 1, nullptr);
}

__declspec(noinline) void cc_send_batch(int batch)
{
    for (int i = 0; i < kBatchSize; ++i)
        cc_enqueue(batch * kBatchSize + i);
    WaitForSingleObject(g_batch_done, INFINITE);
}

__declspec(noinline) void cc_stop_workers()
{
    for (int i = 0; i < kWorkers; ++i)
        cc_enqueue_stop();
}

__declspec(noinline) void cc_dispatch_thread()
{
    for (int batch = 0; batch < kBatches; ++batch)
        cc_send_batch(batch);
    cc_stop_workers();
    WaitForSingleObject(g_done, INFINITE);
}

__declspec(noinline) void cc_task_parse(int i) { g_sink = g_sink + i; }
__declspec(noinline) void cc_task_fast(int i) { g_sink = g_sink - i; }
__declspec(noinline) void cc_task_slow_part(int i) { g_sink = g_sink * 3 + i; }
__declspec(noinline) void cc_task_slow(int task)
{
    for (int i = 0; i < 3; ++i)
        cc_task_slow_part(task + i);
}

__declspec(noinline) void cc_task_run(int task)
{
    for (int i = 0; i < 4; ++i)
        cc_task_parse(task + i);
    if (task % 2 == 0)
    {
        cc_task_fast(task);
        cc_task_fast(task + 1);
    }
    else
        cc_task_slow(task);
}

__declspec(noinline) void cc_batch_signal() { SetEvent(g_batch_done); }

__declspec(noinline) void cc_task_finish()
{
    // The dispatcher sends the next batch only after this event, so the count starts at 0 again first.
    if (InterlockedIncrement(&g_batch_count) == kBatchSize)
    {
        InterlockedExchange(&g_batch_count, 0);
        cc_batch_signal();
    }
}

__declspec(noinline) void cc_worker_thread()
{
    for (;;)
    {
        WaitForSingleObject(g_queue_items, INFINITE);
        EnterCriticalSection(&g_queue_lock);
        int task = g_queue.front();
        g_queue.erase(g_queue.begin());
        LeaveCriticalSection(&g_queue_lock);
        if (task < 0)
            break;
        cc_task_run(task);
        cc_task_finish();
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- a token around a ring of 5 threads
constexpr int kRing = 5, kLaps = 4000;
HANDLE g_ring[kRing]; // auto-reset: thread i's turn

__declspec(noinline) void cc_stamp(int i) { g_sink = g_sink + i; }
__declspec(noinline) void cc_hop(int lap)
{
    for (int i = 0; i < 3; ++i)
        cc_stamp(lap + i);
}

__declspec(noinline) void cc_ring_thread(int index)
{
    for (int lap = 0; lap < kLaps; ++lap)
    {
        WaitForSingleObject(g_ring[index], INFINITE);
        cc_hop(lap);
        SetEvent(g_ring[(index + 1) % kRing]);
    }
    WaitForSingleObject(g_done, INFINITE);
}

// ---- fan out and in: a coordinator, 6 helpers, a shared mutex
constexpr int kHelpers = 6, kRounds = 500;
HANDLE g_go[kHelpers], g_ready[kHelpers]; // auto-reset
HANDLE g_mix_mutex;

__declspec(noinline) void cc_part_mix(int i) { g_sink = g_sink + i; }
__declspec(noinline) void cc_part(int round)
{
    WaitForSingleObject(g_mix_mutex, INFINITE);
    for (int i = 0; i < 4; ++i)
        cc_part_mix(round + i);
    ReleaseMutex(g_mix_mutex);
}

__declspec(noinline) void cc_helper_thread(int index)
{
    for (int round = 0; round < kRounds; ++round)
    {
        WaitForSingleObject(g_go[index], INFINITE);
        cc_part(round);
        SetEvent(g_ready[index]);
    }
    WaitForSingleObject(g_done, INFINITE);
}

__declspec(noinline) void cc_merge_add(int i) { g_sink = g_sink + i; }
__declspec(noinline) void cc_merge()
{
    for (int i = 0; i < kHelpers; ++i)
        cc_merge_add(i);
}

__declspec(noinline) void cc_round()
{
    for (int i = 0; i < kHelpers; ++i)
        SetEvent(g_go[i]);
    WaitForMultipleObjects(kHelpers, g_ready, TRUE, INFINITE);
    cc_merge();
}

__declspec(noinline) void cc_coord_thread()
{
    for (int round = 0; round < kRounds; ++round)
        cc_round();
    WaitForSingleObject(g_done, INFINITE);
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 60);
    std::printf("callcounts: known call counts, %.0f s\n", runtime);
    g_done = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    cc_setup();
    std::vector<std::thread> threads;
    for (int i = 0; i < 4; ++i)
        threads.emplace_back(cc_chain_thread);
    for (int i = 0; i < 2; ++i)
        threads.emplace_back(cc_recurse_thread);
    for (int i = 0; i < 3; ++i)
        threads.emplace_back(cc_shared_thread);
    threads.emplace_back(cc_hot_thread);
    g_mill_go = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    for (int i = 0; i < 4; ++i)
        threads.emplace_back(cc_mill_thread);
    SetEvent(g_mill_go);
    static PingPair pairs[4];
    for (auto& pair : pairs)
    {
        threads.emplace_back(cc_ping_thread, &pair);
        threads.emplace_back(cc_pong_thread, &pair);
    }
    InitializeCriticalSection(&g_queue_lock);
    g_queue_items = CreateSemaphoreW(nullptr, 0, kBatchSize + kWorkers, nullptr);
    g_batch_done = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    for (int i = 0; i < kWorkers; ++i)
        threads.emplace_back(cc_worker_thread);
    threads.emplace_back(cc_dispatch_thread);
    for (auto& ring : g_ring)
        ring = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    for (int i = 0; i < kRing; ++i)
        threads.emplace_back(cc_ring_thread, i);
    SetEvent(g_ring[0]);
    g_mix_mutex = CreateMutexW(nullptr, FALSE, nullptr);
    for (int i = 0; i < kHelpers; ++i)
    {
        g_go[i] = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        g_ready[i] = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        threads.emplace_back(cc_helper_thread, i);
    }
    threads.emplace_back(cc_coord_thread);
    for (int i = 0; i < 8; ++i)
    {
        std::thread(cc_ended_thread).join();
        Sleep(300);
    }
    Sleep(static_cast<DWORD>(runtime * 1000));
    SetEvent(g_done);
    for (auto& t : threads)
        t.join();
    return 0;
}
