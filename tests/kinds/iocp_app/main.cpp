// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// iocp_app: a program built like a boost::asio program. One thread runs io_context::run() (the loop
// is in the library, in third_party/miniasio), a market feed thread posts quotes to it, and the
// pricing service runs as handlers on the io thread.

#include "pricing.h"
#include "work_queue.h"

#include <io_context.hpp>

#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <thread>

namespace market
{
    // Produces quotes every 50 ms and hands them to the io thread.
    class MarketFeed
    {
    public:
        MarketFeed(miniasio::io_context& io, PricingService& pricing) : m_io(io), m_pricing(pricing) {}

        void run(const std::atomic<bool>& stop)
        {
            const char* symbols[] = { "EURUSD", "USDJPY", "GBPUSD" };
            for (uint64_t n = 1; !stop; ++n)
            {
                std::this_thread::sleep_for(std::chrono::milliseconds(50));
                Quote quote{ n, symbols[n % 3], 1.0 + std::sin(n * 0.1) * 0.01, 1.0002 + std::sin(n * 0.1) * 0.01 };
                m_io.post([this, quote] { m_pricing.onQuote(quote); });
            }
        }

    private:
        miniasio::io_context& m_io;
        PricingService& m_pricing;
    };

    // The thread that runs the io_context, as in asio programs.
    class IoThread
    {
    public:
        explicit IoThread(miniasio::io_context& io) : m_io(io) {}
        void run() { m_io.run(); }

    private:
        miniasio::io_context& m_io;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    std::printf("iocp_app: %.0f s\n", runtime);

    miniasio::io_context io;
    market::PricingService pricing;
    market::MarketFeed feed(io, pricing);
    market::IoThread ioThread(io);
    std::atomic<bool> stop{ false };

    std::thread ioRunner([&] { ioThread.run(); });
    std::thread feedRunner([&] { feed.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    feedRunner.join();
    io.stop();
    ioRunner.join();
    std::printf("quotes priced: %llu\n", static_cast<unsigned long long>(pricing.quotes()));
    return 0;
}
