// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <barrier>
#include <stop_token>
#include <thread>
#include <vector>

namespace plant::processing::analysis
{
    // Analyses a batch: the peak on another thread (std::async), and three bands on three band
    // threads that meet at a std::barrier twice per batch (start, done).
    class Analyzer
    {
    public:
        void start();
        double analyze(const std::vector<double>& values);

    private:
        void band(int index, std::stop_token stop);

        static constexpr int Bands = 3;
        const std::vector<double>* m_input = nullptr;
        double m_bands[Bands] = {};
        std::barrier<> m_round{ Bands + 1 };
        std::jthread m_workers[Bands];
    };

    class Spectrum
    {
    public:
        static double peak(const std::vector<double>& values);
        static double band(const std::vector<double>& values, int index);
    };
}
