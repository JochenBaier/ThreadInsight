// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// loops: a function called in a loop that has a loop itself (for the parallel stacks page's loop
// arrows). Reader::run repeats Cycle(): ReadBlock() 4 times, then a sleep; ReadBlock() reads 10
// values (ReadValue, 1 ms each). Poller::run repeats Exchange(): 3 rounds of Transfer(), whose loop
// has two calls, Request() and Wait(), 5 times; then a sleep. With --busy a thread like an asio
// io_context thread: Busy::run never returns, 18 levels of dispatch below it, then a handler loop
// writing about 20,000 events a second (a viewer that stalls loses events: a gap in its stack).

#include "work_queue.h"

#include <windows.h>

#include <atomic>
#include <cstdio>
#include <string_view>
#include <thread>

namespace loops
{
    class Reader
    {
    public:
        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
                Cycle();
        }

    private:
        void Cycle()
        {
            for (int block = 0; block < 4; ++block)
                ReadBlock();
            Sleep(50);
        }
        void ReadBlock()
        {
            for (int i = 0; i < 10; ++i)
                ReadValue();
        }
        void ReadValue() { Sleep(1); m_sum += 1; }

        long long m_sum = 0;
    };

    class Poller
    {
    public:
        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
                Exchange();
        }

    private:
        void Exchange()
        {
            for (int round = 0; round < 3; ++round)
                Transfer();
            Sleep(80);
        }
        void Transfer()
        {
            for (int i = 0; i < 5; ++i)
            {
                Request();
                Wait();
            }
        }
        void Request() { SetEvent(m_event); }
        void Wait() { WaitForSingleObject(m_event, 10); }

        HANDLE m_event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    };
}

namespace loops
{
    class Busy
    {
    public:
        void run(const std::atomic<bool>& stop) { Level1(stop); }

    private:
        void Level1(const std::atomic<bool>& stop) { Level2(stop); }
        void Level2(const std::atomic<bool>& stop) { Level3(stop); }
        void Level3(const std::atomic<bool>& stop) { Level4(stop); }
        void Level4(const std::atomic<bool>& stop) { Level5(stop); }
        void Level5(const std::atomic<bool>& stop) { Level6(stop); }
        void Level6(const std::atomic<bool>& stop) { Level7(stop); }
        void Level7(const std::atomic<bool>& stop) { Level8(stop); }
        void Level8(const std::atomic<bool>& stop) { Level9(stop); }
        void Level9(const std::atomic<bool>& stop) { Level10(stop); }
        void Level10(const std::atomic<bool>& stop) { Level11(stop); }
        void Level11(const std::atomic<bool>& stop) { Level12(stop); }
        void Level12(const std::atomic<bool>& stop) { Level13(stop); }
        void Level13(const std::atomic<bool>& stop) { Level14(stop); }
        void Level14(const std::atomic<bool>& stop) { Level15(stop); }
        void Level15(const std::atomic<bool>& stop) { Level16(stop); }
        void Level16(const std::atomic<bool>& stop) { Level17(stop); }
        void Level17(const std::atomic<bool>& stop) { Level18(stop); }
        void Level18(const std::atomic<bool>& stop)
        {
            while (!stop)
                Handle();
        }
        // One handler: two steps, a look at the queue (a wait call, as asio's handlers end in
        // GetQueuedCompletionStatus: the viewer records down to the waits), a busy wait of about 0.2 ms.
        void Handle()
        {
            Parse();
            Answer();
            WaitForSingleObject(m_queue, 0);
            LARGE_INTEGER start, now, frequency;
            QueryPerformanceFrequency(&frequency);
            QueryPerformanceCounter(&start);
            do
                QueryPerformanceCounter(&now);
            while ((now.QuadPart - start.QuadPart) * 10000 < frequency.QuadPart * 2);
        }
        void Parse() { m_sum += 1; }
        void Answer() { m_sum += 2; }

        long long m_sum = 0;
        HANDLE m_queue = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    std::printf("loops: %.0f s, Reader (a loop in a loop), Poller (a loop of two calls in a loop)\n", runtime);
    std::atomic<bool> stop{ false };
    loops::Reader reader;
    loops::Poller poller;
    std::thread a([&] { reader.run(stop); });
    std::thread b([&] { poller.run(stop); });
    loops::Busy busy;
    bool withBusy = false;
    for (int i = 1; i < argc; ++i)
        withBusy |= std::string_view(argv[i]) == "--busy";
    std::thread c([&] { if (withBusy) busy.run(stop); });
    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    a.join();
    b.join();
    c.join();
    return 0;
}
