// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// vectorargs: functions that take and return whole AVX registers (__vectorcall with __m256), each called the first time
// while the viewer is attached: the hooks' first call of a pair runs C++ code, which cleared the arguments' upper halves
// (add(3, 2) gave 5 5 5 5 0 0 0 0). The program checks its own results and says so by the function it calls:
// vectors_intact, vectors_broken or vectors_not_tested (a CPU without AVX2).
//   --runtime S  seconds to run (default 3600)

#include "work_queue.h"

#include <windows.h>
#include <immintrin.h>
#include <intrin.h>

#include <cstdio>
#include <utility>

namespace
{
    int g_wrong;

    // (A local array: a frame, as most functions have.)
    template <int N>
    __declspec(noinline) __m256 __vectorcall add(__m256 a, __m256 b, __m256 c)
    {
        volatile int frame[8];
        frame[3] = N;
        return _mm256_add_ps(_mm256_add_ps(a, b), _mm256_mul_ps(c, _mm256_set1_ps(static_cast<float>(frame[3]))));
    }

    void expect(__m256 value, float expected)
    {
        alignas(32) float f[8];
        _mm256_store_ps(f, value);
        for (float x : f)
            g_wrong += x != expected;
    }

    template <int... N>
    void add_all(std::integer_sequence<int, N...>)
    {
        (expect(add<N>(_mm256_set1_ps(3), _mm256_set1_ps(2), _mm256_set1_ps(1)), 5.0f + N), ...);
    }

    void vectors_intact() { std::puts("vectorargs: all right"); }
    void vectors_broken() { std::printf("vectorargs: %d wrong values\n", g_wrong); }
    void vectors_not_tested() { std::puts("vectorargs: no AVX2 here"); }
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    if (!IsProcessorFeaturePresent(40 /* PF_AVX2_INSTRUCTIONS_AVAILABLE */))
        vectors_not_tested();
    else
    {
        add_all(std::make_integer_sequence<int, 200>{});
        g_wrong ? vectors_broken() : vectors_intact();
    }
    Sleep(static_cast<DWORD>(runtime * 1000));
}
