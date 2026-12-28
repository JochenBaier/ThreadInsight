// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "load_client.h"

#include <ws2tcpip.h>

#include <chrono>
#include <thread>

namespace net
{
    LoadClient::LoadClient(int id, unsigned short port, int intervalMs) : m_id(id), m_port(port), m_intervalMs(intervalMs)
    {
    }

    void LoadClient::run(const std::atomic<bool>& stop)
    {
        if (!connectToServer())
            return;
        for (int n = 0; !stop; ++n)
        {
            exchange(n);
            std::this_thread::sleep_for(std::chrono::milliseconds(m_intervalMs));
        }
        closesocket(m_socket);
    }

    bool LoadClient::connectToServer()
    {
        m_socket = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_port = htons(m_port);
        inet_pton(AF_INET, "127.0.0.1", &address.sin_addr);
        return connect(m_socket, reinterpret_cast<sockaddr*>(&address), sizeof(address)) == 0;
    }

    void LoadClient::exchange(int n)
    {
        const std::string line = "client " + std::to_string(m_id) + " message " + std::to_string(n) + "\n";
        send(m_socket, line.data(), int(line.size()), 0);
        // The answer, or a "tick" from the server first: read until our own line comes back.
        for (int i = 0; i < 5; ++i)
            if (readLine().rfind("CLIENT", 0) == 0)
                break;
    }

    std::string LoadClient::readLine()
    {
        while (m_buffer.find('\n') == std::string::npos)
        {
            char data[512];
            const int got = recv(m_socket, data, sizeof(data), 0);
            if (got <= 0)
                return {};
            m_buffer.append(data, size_t(got));
        }
        const size_t end = m_buffer.find('\n');
        std::string line = m_buffer.substr(0, end);
        m_buffer.erase(0, end + 1);
        return line;
    }
}
