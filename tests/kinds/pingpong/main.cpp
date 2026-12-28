// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// pingpong: two threads hand a request back and forth with Windows events: the requester prepares
// a request, signals the responder and waits for the answer; the responder waits for a request,
// handles it and signals back. With --deadlock-after <seconds>, the responder forgets to answer
// once: from then on both wait for each other (a deadlock the call tree's wait chain shows). With
// --slow-every <n>, every n-th request takes 1.8 s: a long wait that is normal, not overdue.

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <thread>

namespace pingpong
{
    struct Channel
    {
        HANDLE toResponder = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        HANDLE toRequester = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    };

    class Requester
    {
    public:
        explicit Requester(Channel& channel) : m_channel(channel) {}

        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                prepare();
                SetEvent(m_channel.toResponder);
                WaitForSingleObject(m_channel.toRequester, INFINITE);
                ++m_rounds;
            }
        }

        unsigned long long rounds() const { return m_rounds; }

    private:
        void prepare() { std::this_thread::sleep_for(std::chrono::milliseconds(2)); }

        Channel& m_channel;
        unsigned long long m_rounds = 0;
    };

    class Responder
    {
    public:
        Responder(Channel& channel, double deadlockAfter, int slowEvery)
            : m_channel(channel), m_deadlockAfter(deadlockAfter), m_slowEvery(slowEvery) {}

        void run(const std::atomic<bool>& stop)
        {
            const auto start = std::chrono::steady_clock::now();
            bool forgot = false;
            while (!stop)
            {
                WaitForSingleObject(m_channel.toResponder, INFINITE);
                handle();
                // The bug: once, after a while, the answer is not sent.
                if (!forgot && m_deadlockAfter > 0 &&
                    std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count() >= m_deadlockAfter)
                {
                    forgot = true;
                    continue;
                }
                SetEvent(m_channel.toRequester);
            }
        }

    private:
        void handle()
        {
            bool slow = m_slowEvery > 0 && ++m_handled % m_slowEvery == 0;
            std::this_thread::sleep_for(std::chrono::milliseconds(slow ? 1800 : 3));
        }

        Channel& m_channel;
        double m_deadlockAfter;
        int m_slowEvery;
        unsigned long long m_handled = 0;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    double deadlockAfter = 0;
    int slowEvery = 0;
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--deadlock-after")
            deadlockAfter = std::atof(argv[i + 1]);
        else if (std::string_view(argv[i]) == "--slow-every")
            slowEvery = std::atoi(argv[i + 1]);
    std::printf("pingpong: %.0f s%s\n", runtime, deadlockAfter > 0 ? ", deadlock on purpose" : "");

    pingpong::Channel channel;
    pingpong::Requester requester(channel);
    pingpong::Responder responder(channel, deadlockAfter, slowEvery);
    std::atomic<bool> stop{ false };
    std::thread responderThread([&] { responder.run(stop); });
    std::thread requesterThread([&] { requester.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    std::printf("rounds: %llu\n", requester.rounds());
    // Both threads may wait for each other by now: end the process instead of joining them.
    std::fflush(stdout);
    ExitProcess(0);
}
