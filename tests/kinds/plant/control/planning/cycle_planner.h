// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "../worker_pool.h"

#include <vector>

namespace plant::control::planning
{
    // Plans the jobs of a cycle: several levels of own calls (plan, split, build, balance).
    class CyclePlanner
    {
    public:
        std::vector<Job> plan(unsigned cycle);

    private:
        std::vector<unsigned> splitWork(unsigned total, unsigned parts);
    };

    class ChunkPlan
    {
    public:
        ChunkPlan(unsigned cycle, std::vector<unsigned> sizes) : m_cycle(cycle), m_sizes(std::move(sizes)) {}
        std::vector<Job> build();

    private:
        void balance();

        unsigned m_cycle;
        std::vector<unsigned> m_sizes;
    };
}
