// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "server.h"

#include <algorithm>
#include <cctype>
#include <cstdio>

namespace relay
{
    Archiver::Archiver() : m_thread([this] { run(); })
    {
    }

    Archiver::~Archiver()
    {
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            m_stop = true;
        }
        m_wake.notify_one();
        m_thread.join();
    }

    void Archiver::keep(std::string line)
    {
        {
            std::lock_guard<std::mutex> lock(m_mutex);
            m_lines.push_back(std::move(line));
        }
        m_wake.notify_one();
    }

    void Archiver::run()
    {
        std::unique_lock<std::mutex> lock(m_mutex);
        while (!m_stop)
        {
            m_wake.wait(lock, [this] { return m_stop || !m_lines.empty(); });
            while (!m_lines.empty())
            {
                std::string line = std::move(m_lines.front());
                m_lines.pop_front();
                lock.unlock();
                store(line);
                lock.lock();
            }
        }
    }

    void Archiver::store(const std::string& line)
    {
        m_bytes += line.size();
    }

    Session::Session(tcp::socket socket, Server& server) : m_socket(std::move(socket)), m_server(server)
    {
    }

    void Session::start()
    {
        doRead();
    }

    void Session::doRead()
    {
        auto self = shared_from_this();
        m_socket.async_read_some(boost::asio::buffer(m_data),
            [this, self](const boost::system::error_code& error, size_t bytes) { onRead(error, bytes); });
    }

    void Session::onRead(const boost::system::error_code& error, size_t bytes)
    {
        if (error)
            return; // client gone: the session ends with its last handler
        m_pending.append(m_data, bytes);
        m_reply.clear();
        for (size_t end; (end = m_pending.find('\n')) != std::string::npos;)
        {
            m_reply += answer(m_pending.substr(0, end)) + "\n";
            m_server.lineHandled(m_pending.substr(0, end));
            m_pending.erase(0, end + 1);
        }
        if (m_reply.empty())
        {
            doRead();
            return;
        }
        auto self = shared_from_this();
        boost::asio::async_write(m_socket, boost::asio::buffer(m_reply),
            [this, self](const boost::system::error_code& e, size_t) { onWritten(e); });
    }

    void Session::onWritten(const boost::system::error_code& error)
    {
        if (!error)
            doRead();
    }

    std::string Session::answer(const std::string& line) const
    {
        std::string upper = line;
        std::transform(upper.begin(), upper.end(), upper.begin(), [](unsigned char c) { return char(std::toupper(c)); });
        return upper;
    }

    Server::Server(boost::asio::io_context& io, unsigned short port)
        : m_io(io), m_acceptor(io, tcp::endpoint(boost::asio::ip::make_address("127.0.0.1"), port)), m_heartbeat(io)
    {
        doAccept();
        scheduleHeartbeat();
    }

    void Server::doAccept()
    {
        m_acceptor.async_accept([this](const boost::system::error_code& error, tcp::socket socket) { onAccept(error, std::move(socket)); });
    }

    void Server::onAccept(const boost::system::error_code& error, tcp::socket socket)
    {
        if (!error)
        {
            ++m_sessions;
            std::make_shared<Session>(std::move(socket), *this)->start();
        }
        doAccept();
    }

    void Server::scheduleHeartbeat()
    {
        m_heartbeat.expires_after(std::chrono::milliseconds(500));
        m_heartbeat.async_wait([this](const boost::system::error_code& error) { onHeartbeat(error); });
    }

    void Server::onHeartbeat(const boost::system::error_code& error)
    {
        if (error)
            return;
        report("heartbeat");
        scheduleHeartbeat();
    }

    void Server::report(const char* from)
    {
        std::printf("%s: %d sessions, %llu lines\n", from, m_sessions, m_lines.load());
    }
}
