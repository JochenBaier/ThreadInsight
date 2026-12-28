// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// stacks: threads of one kind in different places at once, for the parallel stacks page. Six
// workers run the same loop (Worker::run → Worker::serve); by their number they stay in one of three
// places: two wait for a job that never comes (Mailbox::take, WaitForSingleObject), two sleep in a
// deep call (Planner::plan → Planner::wait), two sleep in a shallow one (Worker::idle). So the page
// shows one root "6 threads" that splits into three boxes. A seventh thread sets the mailbox's
// event every few seconds, so the waiting two move now and then.

#include "work_queue.h"

#include <windows.h>

#include <chrono>
#include <cstdio>
#include <thread>
#include <vector>

namespace stackdemo
{
    class Mailbox
    {
    public:
        Mailbox() : m_event(CreateEventW(nullptr, FALSE, FALSE, nullptr)) {}
        ~Mailbox() { CloseHandle(m_event); }

        void take() { WaitForSingleObject(m_event, 4000); }
        void post() { SetEvent(m_event); }

    private:
        HANDLE m_event;
    };

    class Planner
    {
    public:
        void plan(int id) { wait(id); }

    private:
        void wait(int id) { std::this_thread::sleep_for(std::chrono::milliseconds(300 + 50 * id)); }
    };

    class Worker
    {
    public:
        Worker(int id, Mailbox& mailbox) : m_id(id), m_mailbox(mailbox) {}

        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
                serve();
        }

    private:
        void serve()
        {
            switch (m_id % 3)
            {
            case 0: m_mailbox.take(); break;
            case 1: m_planner.plan(m_id); break;
            default: idle(); break;
            }
        }

        void idle() { std::this_thread::sleep_for(std::chrono::milliseconds(500)); }

        int m_id;
        Mailbox& m_mailbox;
        Planner m_planner;
    };

    class Postman
    {
    public:
        explicit Postman(Mailbox& mailbox) : m_mailbox(mailbox) {}

        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                std::this_thread::sleep_for(std::chrono::seconds(3));
                m_mailbox.post();
            }
        }

    private:
        Mailbox& m_mailbox;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    std::printf("stacks: %.0f s, six workers in three places\n", runtime);

    stackdemo::Mailbox mailbox;
    std::vector<stackdemo::Worker> workers;
    for (int i = 0; i < 6; ++i)
        workers.emplace_back(i, mailbox);
    stackdemo::Postman postman(mailbox);
    std::atomic<bool> stop{ false };
    std::vector<std::thread> threads;
    for (auto& w : workers)
        threads.emplace_back([&w, &stop] { w.run(stop); });
    threads.emplace_back([&postman, &stop] { postman.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    mailbox.post();
    for (auto& t : threads)
        t.join();
    return 0;
}
