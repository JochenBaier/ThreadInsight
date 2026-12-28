// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// patterns: common C++ threading patterns side by side, each in its own classes and threads, so the
// parallel stacks page can be checked against all of them:
//   TaskPool      3 workers take std::function tasks from a queue (condition_variable::wait with a
//                 predicate); PoolClient submits std::packaged_task and waits on the std::future.
//   Requester     std::async(std::launch::async) per request, future::wait_for, then get (MSVC runs
//                 them on its thread pool).
//   StoppableWorker  std::jthread with a stop_token: condition_variable_any::wait_for(lock, token, ...).
//   Cache         std::shared_mutex: 3 readers (shared_lock), a writer holding it 20 ms every 300 ms.
//   Ticker        a fixed rate with sleep_until (50 ms).
//   AsyncLog      like spdlog's async logger: the threads log into a bounded queue (blocks when full),
//                 one worker writes the file.
//   Messages      like an MQTT client: a network thread calls OnMessage (a callback), which only queues
//                 the message; MessageWorker waits for them (condition_variable::wait_for) and handles them.
//   --runtime S  seconds to run (default 3600)

#include "work_queue.h"

#include <windows.h>

#include <chrono>
#include <condition_variable>
#include <cstdio>
#include <deque>
#include <functional>
#include <future>
#include <map>
#include <mutex>
#include <random>
#include <shared_mutex>
#include <stop_token>
#include <string>
#include <thread>
#include <vector>

using namespace std::chrono_literals;

namespace patterns
{
    // ---- AsyncLog: a bounded queue, one writer thread ------------------------------------------
    class AsyncLog
    {
    public:
        AsyncLog() : m_worker([this] { Run(); }) {}
        ~AsyncLog()
        {
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                m_stop = true;
            }
            m_ready.notify_one();
            m_worker.join();
        }

        void Log(std::string line)
        {
            std::unique_lock<std::mutex> lock(m_mutex);
            m_space.wait(lock, [this] { return m_lines.size() < kCapacity; }); // full: block
            m_lines.push_back(std::move(line));
            lock.unlock();
            m_ready.notify_one();
        }

    private:
        static constexpr size_t kCapacity = 64;

        void Run()
        {
            HANDLE file = CreateFileW(L"patterns.log", GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, 0, nullptr);
            for (;;)
            {
                std::unique_lock<std::mutex> lock(m_mutex);
                m_ready.wait(lock, [this] { return m_stop || !m_lines.empty(); });
                if (m_lines.empty())
                    break;
                std::deque<std::string> batch;
                batch.swap(m_lines);
                lock.unlock();
                m_space.notify_all();
                WriteLines(file, batch);
            }
            CloseHandle(file);
        }

        static void WriteLines(HANDLE file, const std::deque<std::string>& lines)
        {
            for (const auto& line : lines)
            {
                DWORD written = 0;
                WriteFile(file, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
            }
        }

        std::mutex m_mutex;
        std::condition_variable m_ready, m_space;
        std::deque<std::string> m_lines;
        bool m_stop = false;
        std::thread m_worker;
    };

    AsyncLog* g_log = nullptr;
    void Log(const char* what) { g_log->Log(std::string(what) + "\r\n"); }

    // ---- TaskPool: std::function tasks, packaged_task and future --------------------------------
    class TaskPool
    {
    public:
        explicit TaskPool(int threads)
        {
            for (int i = 0; i < threads; ++i)
                m_workers.emplace_back([this] { Work(); });
        }
        ~TaskPool()
        {
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                m_stop = true;
            }
            m_ready.notify_all();
            for (auto& w : m_workers)
                w.join();
        }

        template <class F> auto Submit(F f) -> std::future<decltype(f())>
        {
            auto task = std::make_shared<std::packaged_task<decltype(f())()>>(std::move(f));
            auto result = task->get_future();
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                m_tasks.emplace_back([task] { (*task)(); });
            }
            m_ready.notify_one();
            return result;
        }

    private:
        void Work()
        {
            for (;;)
            {
                std::function<void()> task;
                {
                    std::unique_lock<std::mutex> lock(m_mutex);
                    m_ready.wait(lock, [this] { return m_stop || !m_tasks.empty(); });
                    if (m_tasks.empty())
                        return;
                    task = std::move(m_tasks.front());
                    m_tasks.pop_front();
                }
                task();
            }
        }

        std::mutex m_mutex;
        std::condition_variable m_ready;
        std::deque<std::function<void()>> m_tasks;
        bool m_stop = false;
        std::vector<std::thread> m_workers;
    };

    // A task: some computing (about 5 ms).
    long long Compute(int n)
    {
        long long sum = 0;
        auto end = std::chrono::steady_clock::now() + 5ms;
        while (std::chrono::steady_clock::now() < end)
            sum += n++ % 7;
        return sum;
    }

    class PoolClient
    {
    public:
        explicit PoolClient(TaskPool& pool) : m_pool(pool) {}
        void Run(const std::atomic<bool>& stop)
        {
            for (int i = 0; !stop; ++i)
            {
                auto a = m_pool.Submit([i] { return Compute(i); });
                auto b = m_pool.Submit([i] { return Compute(i + 1); });
                m_sum += a.get() + b.get(); // waits for the workers
                Log("pool round");
                std::this_thread::sleep_for(50ms);
            }
        }

    private:
        TaskPool& m_pool;
        long long m_sum = 0;
    };

    // ---- Requester: std::async and futures ------------------------------------------------------
    int Fetch(int id)
    {
        std::this_thread::sleep_for(std::chrono::milliseconds(10 + id % 20));
        return id * 3;
    }

    class Requester
    {
    public:
        void Run(const std::atomic<bool>& stop)
        {
            for (int id = 0; !stop; ++id)
            {
                auto answer = std::async(std::launch::async, Fetch, id);
                while (answer.wait_for(5ms) != std::future_status::ready)
                    Idle();
                m_sum += answer.get();
                std::this_thread::sleep_for(200ms);
            }
        }

    private:
        void Idle() { ++m_idle; }
        long long m_sum = 0, m_idle = 0;
    };

    // ---- StoppableWorker: std::jthread and stop_token -------------------------------------------
    class StoppableWorker
    {
    public:
        StoppableWorker() : m_thread([this](std::stop_token token) { Run(token); }) {}
        void Kick()
        {
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                ++m_pending;
            }
            m_wake.notify_one();
        }

    private:
        void Run(std::stop_token token)
        {
            while (!token.stop_requested())
            {
                std::unique_lock<std::mutex> lock(m_mutex);
                if (m_wake.wait_for(lock, token, 100ms, [this] { return m_pending > 0; }))
                {
                    --m_pending;
                    lock.unlock();
                    Process();
                }
            }
        }
        void Process() { std::this_thread::sleep_for(3ms); }

        std::mutex m_mutex;
        std::condition_variable_any m_wake;
        int m_pending = 0;
        std::jthread m_thread; // last; stops and joins when destroyed
    };

    // ---- Cache: std::shared_mutex, readers and a writer -----------------------------------------
    class Cache
    {
    public:
        int Lookup(int key)
        {
            std::shared_lock<std::shared_mutex> lock(m_mutex);
            auto it = m_values.find(key);
            return it != m_values.end() ? it->second : -1;
        }
        void Update(int round)
        {
            std::unique_lock<std::shared_mutex> lock(m_mutex);
            for (int k = 0; k < 100; ++k)
                m_values[k] = round + k;
            std::this_thread::sleep_for(20ms); // a slow update: the readers wait
        }

    private:
        std::shared_mutex m_mutex;
        std::map<int, int> m_values;
    };

    class CacheReader
    {
    public:
        explicit CacheReader(Cache& cache) : m_cache(cache) {}
        void Run(const std::atomic<bool>& stop)
        {
            for (int i = 0; !stop; ++i)
            {
                m_sum += m_cache.Lookup(i % 100);
                std::this_thread::sleep_for(2ms);
            }
        }

    private:
        Cache& m_cache;
        long long m_sum = 0;
    };

    class CacheWriter
    {
    public:
        explicit CacheWriter(Cache& cache) : m_cache(cache) {}
        void Run(const std::atomic<bool>& stop)
        {
            for (int round = 0; !stop; ++round)
            {
                m_cache.Update(round);
                std::this_thread::sleep_for(300ms);
            }
        }

    private:
        Cache& m_cache;
    };

    // ---- Ticker: a fixed rate with sleep_until --------------------------------------------------
    class Ticker
    {
    public:
        explicit Ticker(StoppableWorker& worker) : m_worker(worker) {}
        void Run(const std::atomic<bool>& stop)
        {
            auto next = std::chrono::steady_clock::now();
            while (!stop)
            {
                next += 50ms;
                Tick();
                std::this_thread::sleep_until(next);
            }
        }

    private:
        void Tick()
        {
            if (++m_ticks % 4 == 0)
                m_worker.Kick();
        }
        StoppableWorker& m_worker;
        long long m_ticks = 0;
    };

    // ---- Messages: a library's callback thread and a worker queue --------------------------------
    class MessageQueue
    {
    public:
        // The callback the "network library" calls on its thread: only queues the message.
        void OnMessage(int topic, std::string payload)
        {
            {
                std::lock_guard<std::mutex> lock(m_mutex);
                m_messages.emplace_back(topic, std::move(payload));
            }
            m_ready.notify_one();
        }

        bool Next(std::pair<int, std::string>& message)
        {
            std::unique_lock<std::mutex> lock(m_mutex);
            if (!m_ready.wait_for(lock, 200ms, [this] { return !m_messages.empty(); }))
                return false;
            message = std::move(m_messages.front());
            m_messages.pop_front();
            return true;
        }

    private:
        std::mutex m_mutex;
        std::condition_variable m_ready;
        std::deque<std::pair<int, std::string>> m_messages;
    };

    class NetworkClient // the library's thread, receiving messages
    {
    public:
        explicit NetworkClient(std::function<void(int, std::string)> callback) : m_callback(std::move(callback)) {}
        void Run(const std::atomic<bool>& stop)
        {
            std::mt19937 random(5);
            for (int i = 0; !stop; ++i)
            {
                std::this_thread::sleep_for(std::chrono::milliseconds(10 + random() % 40)); // a message arrives
                m_callback(i % 3, "value " + std::to_string(i));
            }
        }

    private:
        std::function<void(int, std::string)> m_callback;
    };

    class MessageWorker
    {
    public:
        explicit MessageWorker(MessageQueue& queue) : m_queue(queue) {}
        void Run(const std::atomic<bool>& stop)
        {
            std::pair<int, std::string> message;
            while (!stop)
                if (m_queue.Next(message))
                    Handle(message);
        }

    private:
        void Handle(const std::pair<int, std::string>& message)
        {
            if (message.first == 0)
                StoreValue(message.second);
            else
                Log("message");
        }
        void StoreValue(const std::string& value) { m_last = value; std::this_thread::sleep_for(1ms); }

        MessageQueue& m_queue;
        std::string m_last;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    std::printf("patterns: %.0f s\n", runtime);
    std::atomic<bool> stop{ false };
    {
        patterns::AsyncLog log;
        patterns::g_log = &log;
        patterns::TaskPool pool(3);
        patterns::Cache cache;
        patterns::MessageQueue messages;
        std::vector<std::thread> threads;
        {
            patterns::StoppableWorker stoppable;
            patterns::PoolClient client(pool);
            patterns::Requester requester;
            patterns::Ticker ticker(stoppable);
            patterns::CacheWriter writer(cache);
            std::vector<patterns::CacheReader> readers(3, patterns::CacheReader(cache));
            patterns::NetworkClient network([&messages](int topic, std::string payload) { messages.OnMessage(topic, std::move(payload)); });
            patterns::MessageWorker worker(messages);
            threads.emplace_back([&] { client.Run(stop); });
            threads.emplace_back([&] { requester.Run(stop); });
            threads.emplace_back([&] { ticker.Run(stop); });
            threads.emplace_back([&] { writer.Run(stop); });
            for (auto& r : readers)
                threads.emplace_back([&r, &stop] { r.Run(stop); });
            threads.emplace_back([&] { network.Run(stop); });
            threads.emplace_back([&] { worker.Run(stop); });
            std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
            stop = true;
            for (auto& t : threads)
                t.join();
        } // the jthread stops
        patterns::g_log = nullptr;
    }
    return 0;
}
