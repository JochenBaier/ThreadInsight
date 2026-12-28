// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "math.h"

namespace plant::util::math
{
    double weightedSum(const double* values, const double* weights, std::size_t count)
    {
        double sum = 0;
        for (std::size_t i = 0; i < count; ++i)
            sum += values[i] * weights[i];
        return sum;
    }

    double clampValue(double value, double low, double high)
    {
        return value < low ? low : value > high ? high : value;
    }

    double polynomial(double x, const double* coefficients, std::size_t count)
    {
        double result = 0;
        for (std::size_t i = count; i-- > 0;)
            result = result * x + coefficients[i];
        return result;
    }
}
