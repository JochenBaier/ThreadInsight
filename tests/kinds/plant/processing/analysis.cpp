// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "analysis.h"

#include <cmath>
#include <future>

namespace plant::processing::analysis
{
    void Analyzer::start()
    {
        for (int i = 0; i < Bands; ++i)
            m_workers[i] = std::jthread([this, i](std::stop_token stop) { band(i, stop); });
    }

    double Analyzer::analyze(const std::vector<double>& values)
    {
        auto peak = std::async(std::launch::async, [&values] { return Spectrum::peak(values); });
        m_input = &values;
        m_round.arrive_and_wait(); // the band threads start
        m_round.arrive_and_wait(); // ... and are done
        double sum = 0;
        for (double b : m_bands)
            sum += b;
        return peak.get() + sum;
    }

    void Analyzer::band(int index, std::stop_token stop)
    {
        while (!stop.stop_requested())
        {
            m_round.arrive_and_wait();
            m_bands[index] = Spectrum::band(*m_input, index);
            m_round.arrive_and_wait();
        }
    }

    double Spectrum::peak(const std::vector<double>& values)
    {
        double best = 0;
        for (std::size_t k = 1; k < values.size() / 2; ++k)
        {
            double re = 0, im = 0;
            for (std::size_t n = 0; n < values.size(); ++n)
            {
                re += values[n] * std::cos(6.283185 * k * n / values.size());
                im -= values[n] * std::sin(6.283185 * k * n / values.size());
            }
            best = std::max(best, std::sqrt(re * re + im * im));
        }
        return best;
    }

    double Spectrum::band(const std::vector<double>& values, int index)
    {
        double energy = 0;
        for (std::size_t n = static_cast<std::size_t>(index); n < values.size(); n += 3)
            energy += values[n] * values[n];
        return energy;
    }
}
