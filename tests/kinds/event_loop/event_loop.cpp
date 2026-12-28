// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "event_loop.h"

#include <algorithm>

namespace net
{
    WinsockSession::WinsockSession()
    {
        WSADATA data;
        WSAStartup(MAKEWORD(2, 2), &data);
    }

    WinsockSession::~WinsockSession()
    {
        WSACleanup();
    }

    void TimerQueue::every(std::chrono::milliseconds interval, std::function<void()> action)
    {
        m_timers.push_back({ interval, Clock::now() + interval, std::move(action) });
    }

    void TimerQueue::runDue()
    {
        const auto now = Clock::now();
        for (auto& t : m_timers)
            if (t.due <= now)
            {
                t.due = now + t.interval;
                t.action();
            }
    }

    std::chrono::milliseconds TimerQueue::untilNext() const
    {
        auto next = Clock::now() + std::chrono::seconds(1);
        for (auto& t : m_timers)
            next = std::min(next, t.due);
        return std::max(std::chrono::milliseconds(0),
            std::chrono::duration_cast<std::chrono::milliseconds>(next - Clock::now()));
    }

    void EventLoop::add(Readable* r)
    {
        m_watched[r->socket()] = r;
    }

    void EventLoop::remove(Readable* r)
    {
        m_watched.erase(r->socket());
    }

    void EventLoop::run(const std::atomic<bool>& stop)
    {
        while (!stop)
        {
            fd_set readable;
            FD_ZERO(&readable);
            for (auto& [s, r] : m_watched)
                FD_SET(s, &readable);
            const auto wait = m_timers.untilNext();
            timeval timeout{ long(wait.count() / 1000), long(wait.count() % 1000 * 1000) };
            const int n = select(0, &readable, nullptr, nullptr, &timeout);
            if (n > 0)
                dispatch(readable);
            m_timers.runDue();
        }
    }

    void EventLoop::dispatch(fd_set& readable)
    {
        // A handler may add or remove sockets: work on a copy.
        std::vector<Readable*> ready;
        for (auto& [s, r] : m_watched)
            if (FD_ISSET(s, &readable))
                ready.push_back(r);
        for (Readable* r : ready)
            r->onReadable();
    }
}
