// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <winsock2.h>

#include <atomic>
#include <chrono>
#include <functional>
#include <map>
#include <vector>

namespace net
{
    // WSAStartup / WSACleanup.
    class WinsockSession
    {
    public:
        WinsockSession();
        ~WinsockSession();
    };

    // Something the loop watches: called when its socket can be read.
    class Readable
    {
    public:
        virtual ~Readable() = default;
        virtual SOCKET socket() const = 0;
        virtual void onReadable() = 0;
    };

    // Timers of the loop: run a function every interval.
    class TimerQueue
    {
    public:
        using Clock = std::chrono::steady_clock;

        void every(std::chrono::milliseconds interval, std::function<void()> action);
        void runDue();
        std::chrono::milliseconds untilNext() const;

    private:
        struct Timer
        {
            std::chrono::milliseconds interval;
            Clock::time_point due;
            std::function<void()> action;
        };
        std::vector<Timer> m_timers;
    };

    // A single-threaded event loop: select() over all sockets, with the timeout set to the next
    // timer. Everything (accepting, reading, answering, timers) runs on the loop's thread.
    class EventLoop
    {
    public:
        void add(Readable* r);
        void remove(Readable* r);
        TimerQueue& timers() { return m_timers; }

        void run(const std::atomic<bool>& stop);

    private:
        void dispatch(fd_set& readable);

        std::map<SOCKET, Readable*> m_watched;
        TimerQueue m_timers;
    };
}
