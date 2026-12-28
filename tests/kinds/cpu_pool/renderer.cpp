// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "renderer.h"

namespace cpu
{
    MandelbrotRenderer::MandelbrotRenderer(int imageWidth, int imageHeight, int maxIterations)
        : m_imageWidth(imageWidth), m_imageHeight(imageHeight), m_maxIterations(maxIterations)
    {
    }

    void MandelbrotRenderer::renderTile(Tile& tile, double zoom) const
    {
        tile.iterations.resize(size_t(tile.width) * tile.height);
        const double scale = 3.0 / (m_imageWidth * zoom);
        const double centerX = -0.743643887037151, centerY = 0.131825904205330;
        for (int py = 0; py < tile.height; ++py)
            for (int px = 0; px < tile.width; ++px)
            {
                const double cr = centerX + (tile.x + px - m_imageWidth / 2) * scale;
                const double ci = centerY + (tile.y + py - m_imageHeight / 2) * scale;
                tile.iterations[size_t(py) * tile.width + px] = iterate(cr, ci);
            }
    }

    uint16_t MandelbrotRenderer::iterate(double cr, double ci) const
    {
        double zr = 0, zi = 0;
        int n = 0;
        while (n < m_maxIterations && zr * zr + zi * zi < 4.0)
        {
            const double t = zr * zr - zi * zi + cr;
            zi = 2 * zr * zi + ci;
            zr = t;
            ++n;
        }
        return static_cast<uint16_t>(n);
    }
}
