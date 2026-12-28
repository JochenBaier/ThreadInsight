// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "filters.h"
#include "../util/math.h"

#include <algorithm>

namespace plant::processing::filters
{
    std::vector<double> FilterChain::apply(const std::vector<double>& values)
    {
        Smoother smoother;
        return smoother.smooth(smoother.smooth(values, 3), 5);
    }

    std::vector<double> Smoother::smooth(const std::vector<double>& values, std::size_t width)
    {
        std::vector<double> result(values.size());
        for (std::size_t i = 0; i < values.size(); ++i)
            result[i] = Window::average(values, i, width);
        return result;
    }

    double Window::average(const std::vector<double>& values, std::size_t at, std::size_t width)
    {
        double window[8] = {}, weights[8] = {};
        std::size_t count = 0;
        for (std::size_t i = at >= width / 2 ? at - width / 2 : 0; i < values.size() && count < std::min<std::size_t>(width, 8); ++i, ++count)
        {
            window[count] = values[i];
            weights[count] = 1.0 / static_cast<double>(width);
        }
        return util::math::weightedSum(window, weights, count);
    }
}
