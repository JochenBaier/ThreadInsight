// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// cpu_pool: CPU bound. A worker pool renders Mandelbrot frames tile by tile (producer -> workers ->
// collector, through queues), and a physics simulation runs flat out on its own thread without
// ever waiting.

#include "pool.h"
#include "simulation.h"

#include <chrono>
#include <cstdio>

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    const unsigned workers = std::max(2u, std::thread::hardware_concurrency() / 2);
    std::printf("cpu_pool: %u workers, %.0f s\n", workers, runtime);

    cpu::MandelbrotRenderer renderer(640, 480, 2000);
    kinds::WorkQueue<cpu::Tile> work, results;
    cpu::TileProducer producer(work, 640, 480, 64);
    cpu::FrameCollector collector(results, producer);
    cpu::PhysicsSimulation simulation(400);
    std::atomic<bool> stop{ false };

    std::vector<cpu::Worker> pool;
    for (unsigned i = 0; i < workers; ++i)
        pool.emplace_back(int(i), renderer, work, results);

    std::vector<std::thread> threads;
    threads.emplace_back([&] { producer.run(stop); });
    for (auto& worker : pool)
        threads.emplace_back([&worker] { worker.run(); });
    std::thread collectorThread([&] { collector.run(); });
    std::thread simulationThread([&] { simulation.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    producer.frameDone(1 << 30);
    for (auto& t : threads)
        t.join();
    collectorThread.join();
    simulationThread.join();
    std::printf("simulation steps: %llu\n", static_cast<unsigned long long>(simulation.steps()));
    return 0;
}
