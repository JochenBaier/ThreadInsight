// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "pricing.h"

#include <cmath>
#include <cstdio>

namespace market
{
    void PricingService::onQuote(const Quote& quote)
    {
        ++m_quotes;
        const double average = movingAverage(quote.symbol, (quote.bid + quote.ask) / 2);
        if (quote.sequence % 20 == 0)
            report(quote, average);
    }

    double PricingService::movingAverage(const std::string& symbol, double mid)
    {
        for (auto& [name, average] : m_averages)
            if (name == symbol)
            {
                // Some work per quote, like a real pricing model.
                double smoothed = average;
                for (int i = 0; i < 20000; ++i)
                    smoothed = smoothed * 0.9999 + mid * 0.0001 + std::sin(i) * 1e-9;
                average = smoothed;
                return average;
            }
        m_averages.emplace_back(symbol, mid);
        return mid;
    }

    void PricingService::report(const Quote& quote, double average)
    {
        std::printf("%llu %s bid %.2f ask %.2f average %.4f\n", static_cast<unsigned long long>(quote.sequence),
            quote.symbol.c_str(), quote.bid, quote.ask, average);
    }
}
