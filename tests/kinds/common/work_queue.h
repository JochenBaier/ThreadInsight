// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <condition_variable>
#include <cstdlib>
#include <deque>
#include <mutex>
#include <optional>
#include <string_view>

namespace kinds
{
    // A blocking queue: pop waits until an item arrives or the queue is closed.
    template <typename T>
    class WorkQueue
    {
    public:
        void push(T item)
        {
            {
                std::lock_guard lock(m_mutex);
                m_items.push_back(std::move(item));
            }
            m_ready.notify_one();
        }

        std::optional<T> pop()
        {
            std::unique_lock lock(m_mutex);
            m_ready.wait(lock, [this] { return !m_items.empty() || m_closed; });
            if (m_items.empty())
                return std::nullopt;
            T item = std::move(m_items.front());
            m_items.pop_front();
            return item;
        }

        void close()
        {
            {
                std::lock_guard lock(m_mutex);
                m_closed = true;
            }
            m_ready.notify_all();
        }

        size_t size() const
        {
            std::lock_guard lock(m_mutex);
            return m_items.size();
        }

    private:
        mutable std::mutex m_mutex;
        std::condition_variable m_ready;
        std::deque<T> m_items;
        bool m_closed = false;
    };

    // "--runtime 30" -> 30; otherwise the default.
    inline double runtimeSeconds(int argc, char** argv, double fallback)
    {
        for (int i = 1; i + 1 < argc; ++i)
            if (std::string_view(argv[i]) == "--runtime")
                return std::atof(argv[i + 1]);
        return fallback;
    }
}
