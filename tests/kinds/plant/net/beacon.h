// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <winsock2.h>

#include <stop_token>
#include <thread>

namespace plant::net
{
    // A UDP beacon on the loopback: the sender sends every 100 ms (sendto), the listener waits for it
    // with select (with a timeout) and recvfrom.
    class Beacon
    {
    public:
        void start();

    private:
        void sendLoop(std::stop_token stop);
        void listenLoop(std::stop_token stop);
        void onBeacon(const char* data, int length);

        SOCKET m_listener = INVALID_SOCKET;
        unsigned short m_port = 0;
        unsigned m_received = 0;
        std::jthread m_sender, m_listenerThread;
    };
}
