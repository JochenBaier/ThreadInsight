// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "cycle_planner.h"

#include <algorithm>

namespace plant::control::planning
{
    std::vector<Job> CyclePlanner::plan(unsigned cycle)
    {
        unsigned total = 4000 + (cycle % 5) * 500;
        return ChunkPlan(cycle, splitWork(total, 6)).build();
    }

    std::vector<unsigned> CyclePlanner::splitWork(unsigned total, unsigned parts)
    {
        std::vector<unsigned> sizes(parts, total / parts);
        sizes.back() += total % parts;
        return sizes;
    }

    std::vector<Job> ChunkPlan::build()
    {
        balance();
        std::vector<Job> jobs;
        for (unsigned i = 0; i < m_sizes.size(); ++i)
            jobs.push_back(Job{ m_cycle, i, m_sizes[i] });
        return jobs;
    }

    void ChunkPlan::balance()
    {
        // Every 7th cycle one chunk is bigger: an uneven cycle.
        if (m_cycle % 7 == 0)
            m_sizes.front() *= 3;
        std::sort(m_sizes.begin(), m_sizes.end(), std::greater<unsigned>());
    }
}
