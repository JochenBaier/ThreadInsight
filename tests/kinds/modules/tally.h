// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// Included by both DLLs: each has its own copy of these functions, and the template one for each type. In the source they
// are one function each (hide one, and all its copies go).
#pragma once

namespace tally
{
    template <typename T>
    class Tally
    {
    public:
        void add(T value) { m_sum += value; }

    private:
        T m_sum = 0;
    };

    inline void note(long& notes) { ++notes; }
}
