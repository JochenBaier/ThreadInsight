// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "beacon.h"

#include <ws2tcpip.h>

#include <chrono>
#include <cstdio>

namespace plant::net
{
    void Beacon::start()
    {
        m_listener = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
        sockaddr_in address{};
        address.sin_family = AF_INET;
        inet_pton(AF_INET, "127.0.0.1", &address.sin_addr);
        bind(m_listener, reinterpret_cast<sockaddr*>(&address), sizeof(address));
        int length = sizeof(address);
        getsockname(m_listener, reinterpret_cast<sockaddr*>(&address), &length);
        m_port = ntohs(address.sin_port);
        m_listenerThread = std::jthread([this](std::stop_token stop) { listenLoop(stop); });
        m_sender = std::jthread([this](std::stop_token stop) { sendLoop(stop); });
    }

    void Beacon::sendLoop(std::stop_token stop)
    {
        SOCKET s = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
        sockaddr_in to{};
        to.sin_family = AF_INET;
        to.sin_port = htons(m_port);
        inet_pton(AF_INET, "127.0.0.1", &to.sin_addr);
        for (unsigned n = 0; !stop.stop_requested(); ++n)
        {
            char text[32];
            int length = std::snprintf(text, sizeof(text), "plant beacon %u", n);
            sendto(s, text, length, 0, reinterpret_cast<sockaddr*>(&to), sizeof(to));
            std::this_thread::sleep_for(std::chrono::milliseconds(100));
        }
        closesocket(s);
    }

    void Beacon::listenLoop(std::stop_token stop)
    {
        while (!stop.stop_requested())
        {
            fd_set readable;
            FD_ZERO(&readable);
            FD_SET(m_listener, &readable);
            timeval timeout{ 0, 500000 };
            if (select(0, &readable, nullptr, nullptr, &timeout) <= 0)
                continue;
            char data[64];
            sockaddr_in from{};
            int fromLength = sizeof(from);
            int length = recvfrom(m_listener, data, sizeof(data), 0, reinterpret_cast<sockaddr*>(&from), &fromLength);
            if (length > 0)
                onBeacon(data, length);
        }
    }

    void Beacon::onBeacon(const char*, int)
    {
        ++m_received;
    }
}
