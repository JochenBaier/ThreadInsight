// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <winsock2.h>

#include <atomic>
#include <string>

namespace net
{
    // A client in its own thread with blocking calls, as another program would be: connects, sends
    // a line every interval and reads the answers.
    class LoadClient
    {
    public:
        LoadClient(int id, unsigned short port, int intervalMs);

        void run(const std::atomic<bool>& stop);

    private:
        bool connectToServer();
        void exchange(int n);
        std::string readLine();

        int m_id;
        unsigned short m_port;
        int m_intervalMs;
        SOCKET m_socket = INVALID_SOCKET;
        std::string m_buffer;
    };
}
