// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "work_queue.h"

#include <atomic>
#include <cstdint>
#include <vector>

namespace files
{
    struct Record
    {
        uint64_t sequence;
        double timestamp;
        int channel;
        double value;
    };

    using Batch = std::vector<Record>;

    // Simulates sensor channels: a value per channel, changing smoothly with some noise.
    class SensorSimulator
    {
    public:
        explicit SensorSimulator(int channels);

        Record sample(int channel, double time);

    private:
        std::vector<double> m_phase;
        uint64_t m_sequence = 0;
        uint32_t m_noise = 12345;
    };

    // Takes a batch of samples of all channels every few milliseconds and queues it for the writer.
    class Acquisition
    {
    public:
        Acquisition(SensorSimulator& sensors, int channels, kinds::WorkQueue<Batch>& output);

        void run(const std::atomic<bool>& stop);
        uint64_t samples() const { return m_samples.load(); }

    private:
        Batch takeBatch(double time);

        SensorSimulator& m_sensors;
        int m_channels;
        kinds::WorkQueue<Batch>& m_output;
        std::atomic<uint64_t> m_samples{ 0 };
    };
}
