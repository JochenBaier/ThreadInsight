// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <atomic>
#include <cstdint>
#include <vector>

namespace cpu
{
    struct Particle
    {
        double x, y, vx, vy;
    };

    // A particle simulation that runs as fast as it can: it never waits, never does I/O. The only
    // thing other threads see is the step counter.
    class PhysicsSimulation
    {
    public:
        explicit PhysicsSimulation(int particles);

        void run(const std::atomic<bool>& stop);
        uint64_t steps() const { return m_steps.load(); }

    private:
        void step(double dt);
        void integrate(double dt);
        void collide();
        void applyGravity(double dt);

        std::vector<Particle> m_particles;
        std::atomic<uint64_t> m_steps{ 0 };
    };
}
