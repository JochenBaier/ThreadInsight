// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// ringbuffer: the smallest data flow between two threads. A producer measures a value every 20 ms
// and pushes it into a ring buffer, which signals an event; a consumer waits on the event, takes
// everything out of the buffer and processes it. Two threads, one signal, a handful of own
// functions: what the viewer shows for it can be read at a glance.

#include "work_queue.h"

#include <windows.h>

#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <thread>

namespace ringdemo
{
    struct Sample
    {
        unsigned long long index = 0;
        double value = 0;
    };

    // A fixed ring of samples guarded by a critical section; push() signals dataReady.
    class RingBuffer
    {
    public:
        RingBuffer() { InitializeCriticalSection(&m_lock); }
        ~RingBuffer()
        {
            DeleteCriticalSection(&m_lock);
            CloseHandle(m_dataReady);
        }

        HANDLE dataReady() const { return m_dataReady; }

        void push(const Sample& sample)
        {
            EnterCriticalSection(&m_lock);
            m_slots[m_head % m_slots.size()] = sample;
            ++m_head;
            if (m_head - m_tail > m_slots.size())
                m_tail = m_head - m_slots.size(); // full: the oldest sample is overwritten
            LeaveCriticalSection(&m_lock);
            SetEvent(m_dataReady);
        }

        bool pop(Sample& sample)
        {
            EnterCriticalSection(&m_lock);
            bool any = m_tail < m_head;
            if (any)
                sample = m_slots[m_tail++ % m_slots.size()];
            LeaveCriticalSection(&m_lock);
            return any;
        }

    private:
        std::array<Sample, 64> m_slots{};
        unsigned long long m_head = 0, m_tail = 0;
        CRITICAL_SECTION m_lock{};
        HANDLE m_dataReady = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    };

    // The user thread: measure, push, wait for the next period.
    class Producer
    {
    public:
        explicit Producer(RingBuffer& buffer) : m_buffer(buffer) {}

        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                m_buffer.push(measure());
                std::this_thread::sleep_for(std::chrono::milliseconds(20));
            }
        }

    private:
        Sample measure()
        {
            ++m_count;
            return Sample{ m_count, std::sin(m_count * 0.05) * 10 };
        }

        RingBuffer& m_buffer;
        unsigned long long m_count = 0;
    };

    // The ring buffer thread: wait for data, take it all out, process each sample.
    class Consumer
    {
    public:
        explicit Consumer(RingBuffer& buffer) : m_buffer(buffer) {}

        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                WaitForSingleObject(m_buffer.dataReady(), 100);
                Sample sample;
                while (m_buffer.pop(sample))
                    process(sample);
            }
        }

        double average() const { return m_count > 0 ? m_sum / m_count : 0; }

    private:
        void process(const Sample& sample)
        {
            m_sum += scale(sample.value);
            ++m_count;
        }

        static double scale(double value) { return value * 0.5 + 1; }

        RingBuffer& m_buffer;
        double m_sum = 0;
        unsigned long long m_count = 0;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600); // an hour: time to look at it in the viewer
    std::printf("ringbuffer: %.0f s, a producer and a consumer\n", runtime);

    ringdemo::RingBuffer buffer;
    ringdemo::Producer producer(buffer);
    ringdemo::Consumer consumer(buffer);
    std::atomic<bool> stop{ false };
    std::thread consumerThread([&] { consumer.run(stop); });
    std::thread producerThread([&] { producer.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    producerThread.join();
    consumerThread.join();
    std::printf("average: %.3f\n", consumer.average());
    return 0;
}
