// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "sensor_hub.h"
#include "../util/math.h"

#include <chrono>
#include <cmath>

namespace plant::sensors
{
    void SampleQueue::push(Sample sample)
    {
        {
            std::lock_guard lock(m_mutex);
            m_samples.push_back(sample);
        }
        m_ready.notify_one();
    }

    bool SampleQueue::pop(Sample& sample, std::stop_token stop)
    {
        std::unique_lock lock(m_mutex);
        if (!m_ready.wait_for(lock, std::chrono::milliseconds(200), [&] { return !m_samples.empty() || stop.stop_requested(); }) || m_samples.empty())
            return false;
        sample = m_samples.front();
        m_samples.pop_front();
        return true;
    }

    void LatestValues::update(int sensor, double value)
    {
        std::unique_lock lock(m_mutex);
        m_values[sensor % Count] = value;
    }

    std::vector<double> LatestValues::snapshot() const
    {
        std::shared_lock lock(m_mutex);
        return std::vector<double>(m_values, m_values + Count);
    }

    void Sensor::run(std::stop_token stop)
    {
        while (!stop.stop_requested())
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
            m_queue.push(Sample{ m_id, acquire() });
        }
    }

    double Sensor::acquire()
    {
        unsigned raw = static_cast<unsigned>(2048 + 1000 * std::sin(++m_count * 0.05 + m_id));
        return Adc::convert(m_id, raw);
    }

    double Adc::convert(int channel, unsigned raw)
    {
        return calibrate(channel, raw * 3.3 / 4096);
    }

    double Adc::calibrate(int channel, double volts)
    {
        const double coefficients[] = { 0.01 * channel, 1.02, -0.001 };
        return util::math::polynomial(volts, coefficients, 3);
    }

    void Aggregator::run(std::stop_token stop)
    {
        Sample sample;
        while (!stop.stop_requested())
        {
            if (!m_queue.pop(sample, stop))
                continue;
            m_values.update(sample.sensor, sample.value);
            m_batch.push_back(sample.value);
            if (m_batch.size() == 20)
                handOver();
        }
    }

    void Aggregator::handOver()
    {
        if (m_pending.valid())
            m_lastResult = m_pending.get(); // waits for the pipeline's result of the batch before
        m_pending = m_sink(std::move(m_batch));
        m_batch.clear();
    }
}
