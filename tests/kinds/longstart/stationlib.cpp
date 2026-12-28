// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// stationlib: a weather station's library. Its global object starts a thread while the DLL loads (the thread runs
// once the loader is done, before the program's own global objects): the first thread seen of the program.

#include "load.h"

#include <atomic>
#include <thread>

namespace stationlib
{
    class Station
    {
    public:
        Station() : m_thread([this] { poll(); }) {}
        ~Station()
        {
            m_stop = true;
            m_thread.detach(); // the loader's lock: no join here
        }
        int reading() const { return m_reading; }

    private:
        void poll()
        {
            load::Load load(load::Option("--calls ", 0) / 2);
            while (!m_stop)
            {
                measure();
                load.tick(20);
            }
        }
        void measure() { m_reading = m_reading * 7 % 101 + 1; }

        std::atomic<bool> m_stop{ false };
        std::atomic<int> m_reading{ 1 };
        std::thread m_thread; // last: starts when the rest is ready
    };

    Station g_station;
}

extern "C" __declspec(dllexport) int Station_Reading() { return stationlib::g_station.reading(); }
