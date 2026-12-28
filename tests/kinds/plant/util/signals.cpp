// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "signals.h"
#include "callbacks.h"
#include "math.h"

#include <synchapi.h>

#pragma comment(lib, "synchronization.lib")

#include <chrono>
#include <mutex>

namespace plant::util
{
    namespace
    {
        template <typename F>
        double nsPerRound(F round)
        {
            constexpr int Rounds = 10'000'000;
            auto start = std::chrono::steady_clock::now();
            for (int i = 0; i < Rounds; ++i)
                round();
            return std::chrono::duration<double, std::nano>(std::chrono::steady_clock::now() - start).count() / Rounds;
        }
    }

    int lockBench()
    {
        CRITICAL_SECTION cs;
        InitializeCriticalSection(&cs);
        SRWLOCK srw = SRWLOCK_INIT;
        std::mutex mutex;
        // From ntdll: GetProcAddress of kernel32 names would hand out the hooks too.
        HMODULE kernel = GetModuleHandleW(L"ntdll.dll");
        auto enter = reinterpret_cast<void(WINAPI*)(LPCRITICAL_SECTION)>(GetProcAddress(kernel, "RtlEnterCriticalSection"));
        auto acquire = reinterpret_cast<void(WINAPI*)(PSRWLOCK)>(GetProcAddress(kernel, "RtlAcquireSRWLockExclusive"));
        auto release = reinterpret_cast<void(WINAPI*)(PSRWLOCK)>(GetProcAddress(kernel, "RtlReleaseSRWLockExclusive"));
        double csHooked = nsPerRound([&] { EnterCriticalSection(&cs); LeaveCriticalSection(&cs); });
        double csDirect = nsPerRound([&] { enter(&cs); LeaveCriticalSection(&cs); });
        double srwHooked = nsPerRound([&] { AcquireSRWLockExclusive(&srw); ReleaseSRWLockExclusive(&srw); });
        double srwDirect = nsPerRound([&] { acquire(&srw); release(&srw); });
        double mutexHooked = nsPerRound([&] { mutex.lock(); mutex.unlock(); });
        std::printf("lock+unlock, ns: CRITICAL_SECTION %.1f (direct %.1f), SRW %.1f (direct %.1f), std::mutex %.1f\n",
            csHooked, csDirect, srwHooked, srwDirect, mutexHooked);
        return 0;
    }

    void Heartbeat::beat()
    {
        m_beat.fetch_add(1);
        m_beat.notify_all();
    }

    void Watchdog::run(std::stop_token stop)
    {
        while (!stop.stop_requested())
        {
            auto seen = m_heartbeat.value();
            m_heartbeat.waitForChange(seen);
            checkCycleTime(m_heartbeat.value());
        }
    }

    void Watchdog::checkCycleTime(std::uint32_t beat)
    {
        ULONGLONG now = GetTickCount64();
        if (now - m_lastBeat > 500 && beat > 1)
            std::printf("watchdog: cycle %u late by %llu ms\n", beat, now - m_lastBeat);
        m_lastBeat = now;
    }

    ConfigWatcher::ConfigWatcher() : m_changed(CreateEventW(nullptr, FALSE, FALSE, nullptr)) {}

    void ConfigWatcher::start()
    {
        RegisterWaitForSingleObject(&m_wait, m_changed, onChanged, this, INFINITE, WT_EXECUTEDEFAULT);
        m_thread = std::jthread([this](std::stop_token stop) { run(stop); });
    }

    void ConfigWatcher::bump()
    {
        InterlockedIncrement(&m_version);
        WakeByAddressSingle(const_cast<LONG*>(&m_version));
        SetEvent(m_changed);
    }

    void ConfigWatcher::run(std::stop_token stop)
    {
        LONG seen = m_version;
        while (!stop.stop_requested())
        {
            LONG expected = seen;
            WaitOnAddress(&m_version, &expected, sizeof(expected), 2000);
            if (m_version != seen)
            {
                seen = m_version;
                reload(seen);
            }
        }
    }

    void ConfigWatcher::reload(LONG version)
    {
        volatile double callbacks = runCallbacks(version);
        (void)callbacks;
        const double coefficients[] = { 1.0, 0.5, 0.25 };
        volatile double gain = math::polynomial(version * 0.01, coefficients, 3);
        (void)gain;
    }

    void CALLBACK ConfigWatcher::onChanged(void* self, BOOLEAN)
    {
        auto* watcher = static_cast<ConfigWatcher*>(self);
        watcher->reload(watcher->m_version);
    }

    void ApcWorker::start()
    {
        m_thread = std::jthread([this](std::stop_token stop) { run(stop); });
    }

    void ApcWorker::post(unsigned cycle)
    {
        QueueUserAPC(apc, m_thread.native_handle(), cycle);
    }

    void ApcWorker::run(std::stop_token stop)
    {
        while (!stop.stop_requested())
            SleepEx(INFINITE, TRUE); // returns after each APC
    }

    void CALLBACK ApcWorker::apc(ULONG_PTR cycle)
    {
        double values[64], weights[64];
        for (int i = 0; i < 64; ++i)
        {
            values[i] = static_cast<double>((cycle + i) % 17);
            weights[i] = 1.0 / (i + 1);
        }
        volatile double compacted = math::weightedSum(values, weights, 64);
        (void)compacted;
    }

    Supervisor::Supervisor()
    {
        m_events[0] = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        m_events[1] = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    }

    void Supervisor::run(std::stop_token stop)
    {
        while (!stop.stop_requested())
        {
            report(WaitForMultipleObjects(2, m_events, TRUE, 3000), true);
            report(WaitForMultipleObjects(2, m_events, FALSE, 3000), false);
        }
    }

    void Supervisor::report(DWORD result, bool all)
    {
        if (result == WAIT_TIMEOUT && ++m_misses % 10 == 1)
            std::printf("supervisor: no sign of life (%s)\n", all ? "both" : "either");
    }
}
