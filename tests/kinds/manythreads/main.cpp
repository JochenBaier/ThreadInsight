// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// manythreads: a thread per connection, 700 of them at once by default (like asio's blocking echo
// server under load). With --threads 4200, more than the runtime has slots (4096): the ones that get
// no slot are not recorded; the page must say how many.
//   manythreads [--threads <n>] [--runtime <seconds>]

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <memory>
#include <string_view>
#include <thread>
#include <vector>

namespace many
{
    class Connection
    {
    public:
        explicit Connection(int id) : m_id(id) {}

        void serve(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                Sleep(100); // waits for the client's next message
                handle();
            }
        }

        unsigned long long handled() const { return m_handled; }

    private:
        void handle() { m_handled += m_id % 7 + 1; }

        int m_id;
        unsigned long long m_handled = 0;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    int threads = 700;
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--threads")
            threads = std::atoi(argv[i + 1]);
    std::printf("manythreads: %d threads, %.0f s\n", threads, runtime);

    std::atomic<bool> stop{ false };
    std::vector<std::unique_ptr<many::Connection>> connections;
    std::vector<std::thread> workers;
    for (int i = 0; i < threads; ++i)
    {
        connections.push_back(std::make_unique<many::Connection>(i));
        workers.emplace_back([&stop, c = connections.back().get()] { c->serve(stop); });
    }
    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    for (auto& t : workers)
        t.join();
    unsigned long long handled = 0;
    for (auto& c : connections)
        handled += c->handled();
    std::printf("handled: %llu\n", handled);
    return 0;
}
