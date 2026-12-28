// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "echo_server.h"

#include <ws2tcpip.h>

#include <algorithm>
#include <cctype>
#include <cstdio>

namespace net
{
    void LineParser::feed(const char* data, size_t size)
    {
        m_buffer.append(data, size);
    }

    bool LineParser::nextLine(std::string& line)
    {
        const size_t end = m_buffer.find('\n');
        if (end == std::string::npos)
            return false;
        line = m_buffer.substr(0, end);
        m_buffer.erase(0, end + 1);
        return true;
    }

    Session::Session(EchoServer& server, SOCKET s) : m_server(server), m_socket(s)
    {
    }

    Session::~Session()
    {
        closesocket(m_socket);
    }

    void Session::onReadable()
    {
        char data[1024];
        const int n = recv(m_socket, data, sizeof(data), 0);
        if (n <= 0)
        {
            m_server.closeSession(this);
            return;
        }
        m_parser.feed(data, size_t(n));
        std::string line;
        while (m_parser.nextLine(line))
            sendLine(answer(line));
    }

    std::string Session::answer(const std::string& line) const
    {
        std::string upper = line;
        std::transform(upper.begin(), upper.end(), upper.begin(), [](unsigned char c) { return char(std::toupper(c)); });
        return upper;
    }

    void Session::sendLine(const std::string& line)
    {
        const std::string data = line + "\n";
        send(m_socket, data.data(), int(data.size()), 0);
    }

    EchoServer::EchoServer(EventLoop& loop, unsigned short port) : m_loop(loop)
    {
        m_listener = ::socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_port = htons(port);
        inet_pton(AF_INET, "127.0.0.1", &address.sin_addr);
        if (bind(m_listener, reinterpret_cast<sockaddr*>(&address), sizeof(address)) != 0 || listen(m_listener, 16) != 0)
            std::printf("cannot listen on port %u\n", port);
        m_loop.add(this);
        m_loop.timers().every(std::chrono::milliseconds(1000), [this] { broadcastTime(); });
    }

    EchoServer::~EchoServer()
    {
        closesocket(m_listener);
    }

    void EchoServer::onReadable()
    {
        const SOCKET client = accept(m_listener, nullptr, nullptr);
        if (client == INVALID_SOCKET)
            return;
        m_sessions.push_back(std::make_unique<Session>(*this, client));
        m_loop.add(m_sessions.back().get());
        std::printf("client connected (%zu sessions)\n", m_sessions.size());
    }

    void EchoServer::closeSession(Session* session)
    {
        m_loop.remove(session);
        auto it = std::find_if(m_sessions.begin(), m_sessions.end(), [&](auto& s) { return s.get() == session; });
        if (it != m_sessions.end())
        {
            m_closed.push_back(std::move(*it)); // still running its onReadable: delete later
            m_sessions.erase(it);
        }
    }

    void EchoServer::broadcastTime()
    {
        m_closed.clear();
        ++m_ticks;
        for (auto& s : m_sessions)
            s->sendLine("tick " + std::to_string(m_ticks));
    }
}
