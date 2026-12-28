// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <cstddef>

namespace plant::util::math
{
    // Small numeric helpers at the bottom of the deep call stacks.
    double weightedSum(const double* values, const double* weights, std::size_t count);
    double clampValue(double value, double low, double high);
    double polynomial(double x, const double* coefficients, std::size_t count);
}
