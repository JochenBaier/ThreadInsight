// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#define LEGACY_EXPORTS
#include "legacy.h"
#include "tally.h"

#include <windows.h>

#include <atomic>

// One of this name in meter.h, too: two classes, each only its file's (hide one: the other stays).
namespace
{
    class Meter
    {
    public:
        void tick() { ++m_ticks; }

    private:
        long m_ticks = 0;
    };
}

namespace legacy
{
    namespace
    {
        std::atomic<int> g_last{ 0 };

        // Another function of the name in tally.h: not a copy of it.
        class Tally
        {
        public:
            void add(int value) { m_sum += value; }

        private:
            int m_sum = 0;
        };

        // Polls every 100 ms (named).
        DWORD WINAPI Poll(void*)
        {
            SetThreadDescription(GetCurrentThread(), L"LegacyPoll");
            tally::Tally<int> polls;
            Tally own;
            Meter meter;
            long notes = 0;
            for (;;)
            {
                Sleep(100);
                g_last = g_last + 1;
                polls.add(1);
                own.add(1);
                tally::note(notes);
                meter.tick();
            }
        }

        // Started while the dll loads: the constructor of a global object (runs in the loader).
        struct Device
        {
            Device() { CloseHandle(CreateThread(nullptr, 0, Poll, nullptr, 0, nullptr)); }
        };
        Device g_device;
    }
}

extern "C" int legacy_read(int row)
{
    return legacy::g_last + row;
}
