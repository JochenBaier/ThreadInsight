// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "acquisition.h"

#include <chrono>
#include <cmath>
#include <thread>

namespace files
{
    SensorSimulator::SensorSimulator(int channels) : m_phase(channels)
    {
        for (int i = 0; i < channels; ++i)
            m_phase[i] = i * 0.7;
    }

    Record SensorSimulator::sample(int channel, double time)
    {
        m_noise = m_noise * 1103515245 + 12345;
        const double noise = ((m_noise >> 16) & 0x7FFF) / 32768.0 - 0.5;
        return { m_sequence++, time, channel, 100.0 * std::sin(time + m_phase[channel]) + noise };
    }

    Acquisition::Acquisition(SensorSimulator& sensors, int channels, kinds::WorkQueue<Batch>& output)
        : m_sensors(sensors), m_channels(channels), m_output(output)
    {
    }

    void Acquisition::run(const std::atomic<bool>& stop)
    {
        const auto start = std::chrono::steady_clock::now();
        auto next = start;
        while (!stop)
        {
            next += std::chrono::milliseconds(5);
            std::this_thread::sleep_until(next);
            const double time = std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count();
            m_output.push(takeBatch(time));
        }
        m_output.close();
    }

    Batch Acquisition::takeBatch(double time)
    {
        Batch batch;
        batch.reserve(m_channels);
        for (int c = 0; c < m_channels; ++c)
            batch.push_back(m_sensors.sample(c, time));
        m_samples.fetch_add(m_channels);
        return batch;
    }
}
