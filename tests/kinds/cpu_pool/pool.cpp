// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "pool.h"

#include <chrono>
#include <cstdio>
#include <map>

namespace cpu
{
    constexpr uint16_t kFrameMark = 0xFFFF; // no pixel has it (iterations < 0xFFFF)

    TileProducer::TileProducer(kinds::WorkQueue<Tile>& work, int imageWidth, int imageHeight, int tileSize)
        : m_work(work), m_imageWidth(imageWidth), m_imageHeight(imageHeight), m_tileSize(tileSize)
    {
    }

    int TileProducer::tilesPerFrame() const
    {
        return ((m_imageWidth + m_tileSize - 1) / m_tileSize) * ((m_imageHeight + m_tileSize - 1) / m_tileSize);
    }

    void TileProducer::run(const std::atomic<bool>& stop)
    {
        for (int frame = 0; !stop; ++frame)
        {
            produceFrame(frame);
            std::unique_lock lock(m_mutex);
            m_done.wait(lock, [&] { return m_lastDone >= frame || stop; });
        }
        m_work.close();
    }

    void TileProducer::produceFrame(int frame)
    {
        for (int y = 0; y < m_imageHeight; y += m_tileSize)
            for (int x = 0; x < m_imageWidth; x += m_tileSize)
            {
                Tile tile;
                tile.frame = frame;
                tile.x = x;
                tile.y = y;
                tile.width = std::min(m_tileSize, m_imageWidth - x);
                tile.height = std::min(m_tileSize, m_imageHeight - y);
                m_work.push(std::move(tile));
            }
    }

    void TileProducer::frameDone(int frame)
    {
        {
            std::lock_guard lock(m_mutex);
            m_lastDone = frame;
        }
        m_done.notify_one();
    }

    Worker::Worker(int id, const MandelbrotRenderer& renderer, kinds::WorkQueue<Tile>& work, kinds::WorkQueue<Tile>& results)
        : m_id(id), m_renderer(renderer), m_work(work), m_results(results)
    {
    }

    void Worker::run()
    {
        while (auto tile = m_work.pop())
        {
            m_renderer.renderTile(*tile, 1.0 + tile->frame * 0.05);
            m_results.push(std::move(*tile));
        }
        m_results.close();
    }

    FrameCollector::FrameCollector(kinds::WorkQueue<Tile>& results, TileProducer& producer)
        : m_results(results), m_producer(producer)
    {
    }

    void FrameCollector::run()
    {
        std::map<int, int> received;
        while (auto tile = m_results.pop())
        {
            addPixels(tile->iterations);
            if (++received[tile->frame] == m_producer.tilesPerFrame())
            {
                received.erase(tile->frame);
                finishFrame(tile->frame);
            }
        }
    }

    // Called for each tile (thousands of pixels) and for each frame (its 4-pixel mark): the muted
    // accumulate under it is called millions of times from run's addPixels, a few from finishFrame's.
    void FrameCollector::addPixels(const std::vector<uint16_t>& pixels)
    {
        for (uint16_t n : pixels)
            accumulate(n);
    }

    // Called for every pixel (muted: too hot to record), now and then it reports: its WriteFile is
    // recorded, the muted accumulate above it has its calls from the runtime's pair table.
    void FrameCollector::accumulate(uint16_t n)
    {
        m_checksum = m_checksum * 31 + n;
        if (++m_accumulated % 20000 == 0 || n == kFrameMark)
            std::printf("accumulated %llu\n", static_cast<unsigned long long>(m_accumulated));
    }

    void FrameCollector::finishFrame(int frame)
    {
        static auto start = std::chrono::steady_clock::now();
        ++m_frames;
        addPixels({ uint16_t(frame), 0, 0, kFrameMark }); // the frame's mark in the checksum (printed)
        const double seconds = std::chrono::duration<double>(std::chrono::steady_clock::now() - start).count();
        std::printf("frame %d done, %.1f frames/s, checksum %016llx\n", frame, m_frames / seconds,
            static_cast<unsigned long long>(m_checksum));
        m_producer.frameDone(frame);
    }
}
