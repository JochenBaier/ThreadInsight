// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// A steady load for longstart: calls per second spread over 256 functions, none of them hot enough to be muted alone.
#pragma once

#include <windows.h>

#include <cstdlib>
#include <cstring>
#include <utility>

namespace load
{
    // From the command line itself: the library's thread runs before the C runtime has made argv.
    inline double Option(const char* name, double otherwise)
    {
        const char* at = std::strstr(GetCommandLineA(), name);
        return at ? std::atof(at + std::strlen(name)) : otherwise;
    }

    template <int N>
    __declspec(noinline) int Step(int value) { return value * 31 + N; }

    template <int... N>
    int Round(int value, std::integer_sequence<int, N...>)
    {
        ((value = Step<N>(value)), ...);
        return value;
    }

    // One tick of `ms`: sleeps, then makes the calls due by now (by the clock: a Sleep takes longer than asked).
    class Load
    {
    public:
        explicit Load(double callsPerSecond) : m_rounds(callsPerSecond / 256) { QueryPerformanceFrequency(&m_frequency); QueryPerformanceCounter(&m_start); }
        void tick(DWORD ms)
        {
            Sleep(ms);
            LARGE_INTEGER now;
            QueryPerformanceCounter(&now);
            double due = m_rounds * static_cast<double>(now.QuadPart - m_start.QuadPart) / static_cast<double>(m_frequency.QuadPart);
            for (; m_done < due; m_done++)
                m_value = Round(m_value, std::make_integer_sequence<int, 256>());
        }

    private:
        double m_rounds;
        double m_done = 0;
        volatile int m_value = 1;
        LARGE_INTEGER m_frequency{}, m_start{};
    };
}
