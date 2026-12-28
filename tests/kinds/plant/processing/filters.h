// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <cstddef>
#include <vector>

namespace plant::processing::filters
{
    // The filter stage: chain -> smoother -> window -> weighted sum (deep own calls).
    class FilterChain
    {
    public:
        std::vector<double> apply(const std::vector<double>& values);
    };

    class Smoother
    {
    public:
        std::vector<double> smooth(const std::vector<double>& values, std::size_t width);
    };

    class Window
    {
    public:
        static double average(const std::vector<double>& values, std::size_t at, std::size_t width);
    };
}
