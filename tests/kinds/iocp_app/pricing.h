// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <cstdint>
#include <string>
#include <vector>

namespace market
{
    struct Quote
    {
        uint64_t sequence;
        std::string symbol;
        double bid, ask;
    };

    // Keeps a moving average per symbol and reports every 20th quote.
    class PricingService
    {
    public:
        void onQuote(const Quote& quote);
        uint64_t quotes() const { return m_quotes; }

    private:
        double movingAverage(const std::string& symbol, double mid);
        void report(const Quote& quote, double average);

        std::vector<std::pair<std::string, double>> m_averages;
        uint64_t m_quotes = 0;
    };
}
