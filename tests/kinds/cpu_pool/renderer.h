// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <cstdint>
#include <vector>

namespace cpu
{
    // A part of the picture. The workers fill in the iteration counts.
    struct Tile
    {
        int frame = 0;
        int x = 0, y = 0, width = 0, height = 0;
        std::vector<uint16_t> iterations;
    };

    // Computes the Mandelbrot set: pure CPU work, no waiting, no I/O.
    class MandelbrotRenderer
    {
    public:
        MandelbrotRenderer(int imageWidth, int imageHeight, int maxIterations);

        void renderTile(Tile& tile, double zoom) const;

    private:
        uint16_t iterate(double cr, double ci) const;

        int m_imageWidth;
        int m_imageHeight;
        int m_maxIterations;
    };
}
