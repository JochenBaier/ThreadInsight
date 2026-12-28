// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "simulation.h"

#include <cmath>

namespace cpu
{
    PhysicsSimulation::PhysicsSimulation(int particles)
    {
        m_particles.reserve(particles);
        for (int i = 0; i < particles; ++i)
            m_particles.push_back({ std::fmod(i * 0.618, 1.0), std::fmod(i * 0.382, 1.0), 0.01 * std::sin(i), 0.01 * std::cos(i) });
    }

    void PhysicsSimulation::run(const std::atomic<bool>& stop)
    {
        while (!stop)
        {
            step(0.001);
            m_steps.fetch_add(1, std::memory_order_relaxed);
        }
    }

    void PhysicsSimulation::step(double dt)
    {
        applyGravity(dt);
        integrate(dt);
        collide();
    }

    void PhysicsSimulation::applyGravity(double dt)
    {
        for (auto& p : m_particles)
            p.vy -= 9.81 * dt * 0.01;
    }

    void PhysicsSimulation::integrate(double dt)
    {
        for (auto& p : m_particles)
        {
            p.x += p.vx * dt;
            p.y += p.vy * dt;
        }
    }

    void PhysicsSimulation::collide()
    {
        // O(n^2) on purpose: some real work per step.
        for (size_t i = 0; i < m_particles.size(); ++i)
        {
            auto& a = m_particles[i];
            if (a.y < 0)
            {
                a.y = -a.y;
                a.vy = -a.vy * 0.9;
            }
            for (size_t j = i + 1; j < m_particles.size(); ++j)
            {
                auto& b = m_particles[j];
                const double dx = a.x - b.x, dy = a.y - b.y;
                if (dx * dx + dy * dy < 1e-6)
                    std::swap(a.vx, b.vx);
            }
        }
    }
}
