// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

namespace plant::util
{
    // Lambdas in the shapes whose compiler names have little outside angle brackets: a lambda
    // passed as a C callback (MSVC: <lambda_…>::<lambda_invoker_cdecl>), one at namespace scope, a
    // generic one, one inside another, and a scope guard with a lambda. ThreadInsight used to show
    // some of them as "::".
    double runCallbacks(int n);
}
