// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <windows.h>

#include <atomic>
#include <cstdint>

namespace gui
{
    constexpr UINT WM_PRIMES_FOUND = WM_APP + 1; // wParam: primes found so far, lParam: last prime

    // Counts primes in chunks in the background and posts the progress to the window. Between
    // chunks it waits for a "continue" event, which the window sets on every timer tick.
    class PrimeWorker
    {
    public:
        explicit PrimeWorker(HWND target);
        ~PrimeWorker();

        void run(const std::atomic<bool>& stop);
        void resume() { SetEvent(m_resume); }

    private:
        uint64_t searchChunk(uint64_t from, uint64_t count);
        static bool isPrime(uint64_t n);

        HWND m_target;
        HANDLE m_resume;
        uint64_t m_found = 0;
    };
}
