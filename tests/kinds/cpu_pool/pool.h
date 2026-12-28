// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "renderer.h"
#include "work_queue.h"

#include <atomic>
#include <condition_variable>
#include <mutex>
#include <thread>
#include <vector>

namespace cpu
{
    // Splits each frame into tiles for the workers, and starts the next frame when the
    // collector has all tiles of the current one.
    class TileProducer
    {
    public:
        TileProducer(kinds::WorkQueue<Tile>& work, int imageWidth, int imageHeight, int tileSize);

        void run(const std::atomic<bool>& stop);
        void frameDone(int frame);
        int tilesPerFrame() const;

    private:
        void produceFrame(int frame);

        kinds::WorkQueue<Tile>& m_work;
        int m_imageWidth, m_imageHeight, m_tileSize;
        std::mutex m_mutex;
        std::condition_variable m_done;
        int m_lastDone = -1;
    };

    // Renders tiles: takes one from the work queue, computes it, hands it to the collector.
    class Worker
    {
    public:
        Worker(int id, const MandelbrotRenderer& renderer, kinds::WorkQueue<Tile>& work, kinds::WorkQueue<Tile>& results);

        void run();

    private:
        int m_id;
        const MandelbrotRenderer& m_renderer;
        kinds::WorkQueue<Tile>& m_work;
        kinds::WorkQueue<Tile>& m_results;
    };

    // Puts the tiles of a frame together and reports frames per second.
    class FrameCollector
    {
    public:
        FrameCollector(kinds::WorkQueue<Tile>& results, TileProducer& producer);

        void run();

    private:
        void finishFrame(int frame);
        void addPixels(const std::vector<uint16_t>& pixels);
        void accumulate(uint16_t n);

        kinds::WorkQueue<Tile>& m_results;
        TileProducer& m_producer;
        uint64_t m_checksum = 0;
        uint64_t m_accumulated = 0;
        int m_frames = 0;
    };
}
