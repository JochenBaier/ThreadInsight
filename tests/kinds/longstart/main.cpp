// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// longstart: a program that needs seconds before main: a global object loads its maps, one tile after the other
// (--before SECONDS, default 5). A library's thread (stationlib.dll) runs meanwhile. Then main, and a thread it starts.
// --calls N: N calls a second in all: half of them by the library's thread, half by the start, then by the drawing thread.

#include "load.h"

#include <atomic>
#include <thread>

extern "C" __declspec(dllimport) int Station_Reading();

namespace longstart
{
    class Maps
    {
    public:
        Maps()
        {
            load::Load load(load::Option("--calls ", 0) / 2);
            for (ULONGLONG end = GetTickCount64() + static_cast<ULONGLONG>(load::Option("--before ", 5) * 1000); GetTickCount64() < end;)
                loadTile(load);
        }
        int tiles() const { return m_tiles; }

    private:
        void loadTile(load::Load& load)
        {
            load.tick(20);
            ++m_tiles;
        }
        int m_tiles = 0;
    };

    Maps g_maps;

    void draw(int& frames) { frames += Station_Reading() > 0; }

    void drawing(const std::atomic<bool>& stop)
    {
        load::Load load(load::Option("--calls ", 0) / 2);
        for (int frames = 0; !stop; load.tick(20))
            draw(frames);
    }
}

#ifdef FRAMEWORK
int Program() // called by the framework's WinMain (frame.cpp)
#else
int main()
#endif
{
    std::atomic<bool> stop{ false };
    std::thread drawer([&] { longstart::drawing(stop); });
    for (double left = load::Option("--runtime ", 20); left > 0; left -= 0.2)
        Sleep(200);
    stop = true;
    drawer.join();
    return longstart::g_maps.tiles() > 0 ? 0 : 1;
}
