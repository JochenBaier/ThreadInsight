// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "prime_worker.h"

namespace gui
{
    PrimeWorker::PrimeWorker(HWND target) : m_target(target), m_resume(CreateEventW(nullptr, FALSE, FALSE, nullptr))
    {
    }

    PrimeWorker::~PrimeWorker()
    {
        CloseHandle(m_resume);
    }

    void PrimeWorker::run(const std::atomic<bool>& stop)
    {
        uint64_t next = 1'000'000'000;
        while (!stop)
        {
            if (WaitForSingleObject(m_resume, 500) != WAIT_OBJECT_0)
                continue;
            const uint64_t last = searchChunk(next, 20'000);
            next += 20'000;
            PostMessageW(m_target, WM_PRIMES_FOUND, WPARAM(m_found), LPARAM(last));
        }
    }

    uint64_t PrimeWorker::searchChunk(uint64_t from, uint64_t count)
    {
        uint64_t last = 0;
        for (uint64_t n = from; n < from + count; ++n)
            if (isPrime(n))
            {
                ++m_found;
                last = n;
            }
        return last;
    }

    bool PrimeWorker::isPrime(uint64_t n)
    {
        if (n < 2 || n % 2 == 0)
            return n == 2;
        for (uint64_t d = 3; d * d <= n; d += 2)
            if (n % d == 0)
                return false;
        return true;
    }
}
