// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

#include <boost/asio.hpp>

#include <atomic>
#include <condition_variable>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>

namespace relay
{
    using boost::asio::ip::tcp;

    class Server;

    // Keeps the lines the sessions read, on a thread of its own: Session::onRead hands each line
    // over (notify_one), so a socket read handler of the io thread wakes another thread.
    class Archiver
    {
    public:
        Archiver();
        ~Archiver();

        void keep(std::string line);

    private:
        void run();
        void store(const std::string& line);

        std::mutex m_mutex;
        std::condition_variable m_wake;
        std::deque<std::string> m_lines;
        bool m_stop = false;
        size_t m_bytes = 0;
        std::thread m_thread;
    };

    // One client: reads lines, answers each in upper case (async_read_some / async_write).
    class Session : public std::enable_shared_from_this<Session>
    {
    public:
        Session(tcp::socket socket, Server& server);

        void start();

    private:
        void doRead();
        void onRead(const boost::system::error_code& error, size_t bytes);
        void onWritten(const boost::system::error_code& error);
        std::string answer(const std::string& line) const;

        tcp::socket m_socket;
        Server& m_server;
        char m_data[1024];
        std::string m_pending;
        std::string m_reply;
    };

    // Accepts clients, counts lines, and reports once a second (steady_timer).
    class Server
    {
    public:
        Server(boost::asio::io_context& io, unsigned short port);

        void lineHandled(std::string line)
        {
            ++m_lines;
            m_archiver.keep(std::move(line));
        }
        void report(const char* from);

    private:
        void doAccept();
        void onAccept(const boost::system::error_code& error, tcp::socket socket);
        void scheduleHeartbeat();
        void onHeartbeat(const boost::system::error_code& error);

        boost::asio::io_context& m_io;
        tcp::acceptor m_acceptor;
        boost::asio::steady_timer m_heartbeat;
        std::atomic<unsigned long long> m_lines{ 0 };
        int m_sessions = 0;
        Archiver m_archiver;
    };
}
