// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "../common.h"

#include <atomic>
#include <cstdint>
#include <functional>
#include <stop_token>
#include <thread>

namespace plant::util
{
    // An uncontended CRITICAL_SECTION, SRW lock and std::mutex, 10 million times each: through the
    // import table (ThreadInsight's hook when it is on) and straight to the OS function. Prints ns per
    // lock and unlock.
    int lockBench();

    // The scheduler beats once per cycle; the watchdog waits for the next beat with C++20
    // std::atomic::wait (WaitOnAddress inside the C++ runtime).
    class Heartbeat
    {
    public:
        void beat();
        std::uint32_t value() const { return m_beat.load(); }
        void waitForChange(std::uint32_t seen) const { m_beat.wait(seen); }

    private:
        std::atomic<std::uint32_t> m_beat{ 0 };
    };

    class Watchdog
    {
    public:
        explicit Watchdog(Heartbeat& heartbeat) : m_heartbeat(heartbeat) {}
        void start() { m_thread = std::jthread([this](std::stop_token stop) { run(stop); }); }

    private:
        void run(std::stop_token stop);
        void checkCycleTime(std::uint32_t beat);

        Heartbeat& m_heartbeat;
        ULONGLONG m_lastBeat = GetTickCount64();
        std::jthread m_thread;
    };

    // A version number other threads wait on with WaitOnAddress (raw Win32), woken by
    // WakeByAddressSingle; a change also signals an event that a thread pool wait
    // (RegisterWaitForSingleObject) reacts to.
    class ConfigWatcher
    {
    public:
        ConfigWatcher();
        void start();
        void bump(); // a new configuration

    private:
        void run(std::stop_token stop);
        void reload(LONG version);
        static void CALLBACK onChanged(void* self, BOOLEAN timedOut);

        volatile LONG m_version = 0;
        HANDLE m_changed;
        HANDLE m_wait = nullptr;
        std::jthread m_thread;
    };

    // A thread that sleeps alertable (SleepEx) and runs the work queued to it with QueueUserAPC.
    class ApcWorker
    {
    public:
        void start();
        void post(unsigned cycle);

    private:
        void run(std::stop_token stop);
        static void CALLBACK apc(ULONG_PTR cycle);

        std::jthread m_thread;
    };

    // Waits until both the pipeline and the recorder said they are alive (WaitForMultipleObjects,
    // wait for all), then for either of them (wait for any).
    class Supervisor
    {
    public:
        Supervisor();
        void start() { m_thread = std::jthread([this](std::stop_token stop) { run(stop); }); }
        HANDLE pipelineAlive() const { return m_events[0]; }
        HANDLE recorderAlive() const { return m_events[1]; }

    private:
        void run(std::stop_token stop);
        void report(DWORD result, bool all);

        HANDLE m_events[2];
        unsigned m_misses = 0;
        std::jthread m_thread;
    };
}
