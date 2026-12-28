// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include "event_loop.h"

#include <memory>
#include <string>

namespace net
{
    // Splits received bytes into lines.
    class LineParser
    {
    public:
        void feed(const char* data, size_t size);
        bool nextLine(std::string& line);

    private:
        std::string m_buffer;
    };

    class EchoServer;

    // One client connection: answers every line with the line in upper case.
    class Session : public Readable
    {
    public:
        Session(EchoServer& server, SOCKET s);
        ~Session() override;

        SOCKET socket() const override { return m_socket; }
        void onReadable() override;
        void sendLine(const std::string& line);

    private:
        std::string answer(const std::string& line) const;

        EchoServer& m_server;
        SOCKET m_socket;
        LineParser m_parser;
    };

    // Accepts clients on a port and greets all of them once a second (a timer of the loop).
    class EchoServer : public Readable
    {
    public:
        EchoServer(EventLoop& loop, unsigned short port);
        ~EchoServer() override;

        SOCKET socket() const override { return m_listener; }
        void onReadable() override;
        void closeSession(Session* session);

    private:
        void broadcastTime();

        EventLoop& m_loop;
        SOCKET m_listener;
        std::vector<std::unique_ptr<Session>> m_sessions;
        std::vector<std::unique_ptr<Session>> m_closed;
        int m_ticks = 0;
    };
}
