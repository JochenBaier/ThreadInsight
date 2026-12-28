// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// pipeline: three threads in a row, each with several levels of its own calls before it signals or
// waits, for the replay's threads over time. Producer::run reads a sample (Sensor::read → acquire,
// calibrate → applyOffsets, filter → smooth), packs it (Packer::pack → checksum, stamp), pushes it
// (FrameQueue::push: a CRITICAL_SECTION, then SetEvent) and sleeps 5 ms. Worker::run waits for a
// frame (FrameQueue::pop → WaitForSingleObject), analyzes it (Analyzer::analyze → transform → fft,
// peaks; classify → score) and passes the result on (ResultQueue::push → SetEvent). Writer::run
// waits for results, formats them and writes a line to a file in %TEMP% (WriteFile, every 20 lines
// FlushFileBuffers). The work is busy waiting (a few hundred µs to 1.5 ms), so each call has a
// width on the timeline. Runs an hour by default (--runtime <seconds>).

#include <windows.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <string>
#include <string_view>
#include <thread>

namespace pipeline
{
    // Busy for a while: work the timeline shows as a box of that width.
    void spin(int microseconds)
    {
        LARGE_INTEGER frequency, start, now;
        QueryPerformanceFrequency(&frequency);
        QueryPerformanceCounter(&start);
        do
            QueryPerformanceCounter(&now);
        while ((now.QuadPart - start.QuadPart) * 1000000 / frequency.QuadPart < microseconds);
    }

    struct Sample
    {
        double values[16] = {};
        unsigned long long number = 0;
    };

    struct Frame
    {
        Sample sample;
        unsigned checksum = 0;
        unsigned long long stamp = 0;
    };

    struct Result
    {
        unsigned long long number = 0;
        int peaks = 0;
        double score = 0;
    };

    // A queue between two threads: a critical section and an auto-reset event.
    template <typename T>
    class Queue
    {
    public:
        Queue() { InitializeCriticalSection(&m_lock); }
        ~Queue()
        {
            DeleteCriticalSection(&m_lock);
            CloseHandle(m_ready);
        }

        void put(const T& item)
        {
            EnterCriticalSection(&m_lock);
            m_items.push_back(item);
            LeaveCriticalSection(&m_lock);
            SetEvent(m_ready);
        }

        bool take(T& item, const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                EnterCriticalSection(&m_lock);
                bool any = !m_items.empty();
                if (any)
                {
                    item = m_items.front();
                    m_items.pop_front();
                }
                LeaveCriticalSection(&m_lock);
                if (any)
                    return true;
                WaitForSingleObject(m_ready, 100);
            }
            return false;
        }

    private:
        CRITICAL_SECTION m_lock;
        HANDLE m_ready = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        std::deque<T> m_items;
    };

    class FrameQueue
    {
    public:
        void push(const Frame& frame) { m_queue.put(frame); }
        bool pop(Frame& frame, const std::atomic<bool>& stop) { return m_queue.take(frame, stop); }

    private:
        Queue<Frame> m_queue;
    };

    class ResultQueue
    {
    public:
        void push(const Result& result) { m_queue.put(result); }
        bool pop(Result& result, const std::atomic<bool>& stop) { return m_queue.take(result, stop); }

    private:
        Queue<Result> m_queue;
    };

    class Sensor
    {
    public:
        Sample read()
        {
            Sample s = acquire();
            calibrate(s);
            filter(s);
            return s;
        }

    private:
        Sample acquire()
        {
            spin(600);
            Sample s;
            s.number = ++m_count;
            for (int i = 0; i < 16; i++)
                s.values[i] = (m_count * 7 + i * 13) % 100 / 10.0;
            return s;
        }

        void calibrate(Sample& s) { applyOffsets(s); }

        void applyOffsets(Sample& s)
        {
            spin(300);
            for (double& v : s.values)
                v += 0.5;
        }

        void filter(Sample& s) { smooth(s); }

        void smooth(Sample& s)
        {
            spin(400);
            for (int i = 1; i < 16; i++)
                s.values[i] = (s.values[i] + s.values[i - 1]) / 2;
        }

        unsigned long long m_count = 0;
    };

    class Packer
    {
    public:
        Frame pack(const Sample& sample)
        {
            Frame f;
            f.sample = sample;
            f.checksum = checksum(sample);
            f.stamp = stamp();
            return f;
        }

    private:
        unsigned checksum(const Sample& s)
        {
            spin(200);
            unsigned sum = 0;
            for (double v : s.values)
                sum = sum * 31 + static_cast<unsigned>(v * 100);
            return sum;
        }

        unsigned long long stamp() { return GetTickCount64(); }
    };

    class Producer
    {
    public:
        explicit Producer(FrameQueue& out) : m_out(out) {}

        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                Sample s = m_sensor.read();
                Frame f = m_packer.pack(s);
                m_out.push(f);
                std::this_thread::sleep_for(std::chrono::milliseconds(5));
            }
        }

    private:
        FrameQueue& m_out;
        Sensor m_sensor;
        Packer m_packer;
    };

    class Analyzer
    {
    public:
        Result analyze(const Frame& frame)
        {
            Result r;
            r.number = frame.sample.number;
            r.peaks = transform(frame);
            r.score = classify(r.peaks);
            return r;
        }

    private:
        int transform(const Frame& frame)
        {
            fft(frame);
            return peaks(frame);
        }

        void fft(const Frame&) { spin(1500); }

        int peaks(const Frame& frame)
        {
            spin(500);
            int n = 0;
            for (int i = 1; i < 15; i++)
                if (frame.sample.values[i] > frame.sample.values[i - 1] && frame.sample.values[i] > frame.sample.values[i + 1])
                    n++;
            return n;
        }

        double classify(int peaks) { return score(peaks); }

        double score(int peaks)
        {
            spin(300);
            return peaks * 1.5;
        }
    };

    class Worker
    {
    public:
        Worker(FrameQueue& in, ResultQueue& out) : m_in(in), m_out(out) {}

        void run(const std::atomic<bool>& stop)
        {
            Frame f;
            while (m_in.pop(f, stop))
                m_out.push(m_analyzer.analyze(f));
        }

    private:
        FrameQueue& m_in;
        ResultQueue& m_out;
        Analyzer m_analyzer;
    };

    class Writer
    {
    public:
        explicit Writer(ResultQueue& in) : m_in(in)
        {
            wchar_t folder[MAX_PATH];
            GetTempPathW(MAX_PATH, folder);
            std::wstring path = std::wstring(folder) + L"pipeline_results.txt";
            m_file = CreateFileW(path.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        }

        ~Writer() { CloseHandle(m_file); }

        void run(const std::atomic<bool>& stop)
        {
            Result r;
            while (m_in.pop(r, stop))
                writeRecord(format(r));
        }

    private:
        std::string format(const Result& r)
        {
            spin(300);
            char line[96];
            std::snprintf(line, sizeof line, "%llu peaks=%d score=%.1f\r\n", r.number, r.peaks, r.score);
            return line;
        }

        void writeRecord(const std::string& line)
        {
            DWORD written = 0;
            WriteFile(m_file, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
            if (++m_lines % 20 == 0)
                FlushFileBuffers(m_file);
        }

        ResultQueue& m_in;
        HANDLE m_file = INVALID_HANDLE_VALUE;
        unsigned long long m_lines = 0;
    };
}

int main(int argc, char** argv)
{
    double runtime = 3600;
    for (int i = 1; i < argc; i++)
        if (std::string_view(argv[i]) == "--runtime" && i + 1 < argc)
            runtime = std::atof(argv[++i]);

    std::atomic<bool> stop{false};
    pipeline::FrameQueue frames;
    pipeline::ResultQueue results;
    pipeline::Producer producer(frames);
    pipeline::Worker worker(frames, results);
    pipeline::Writer writer(results);
    std::thread a([&] { producer.run(stop); });
    std::thread b([&] { worker.run(stop); });
    std::thread c([&] { writer.run(stop); });
    std::printf("pipeline: producer -> worker -> writer, %.0f s\n", runtime);
    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    a.join();
    b.join();
    c.join();
    return 0;
}
