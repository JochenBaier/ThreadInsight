// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// asio_app: a server with real boost::asio. One thread runs io_context::run() (accepting clients,
// reading and answering their lines, a heartbeat timer). A stats thread posts work to it with
// boost::asio::post, and three client threads use blocking sockets, as other programs would.

#include "server.h"
#include "work_queue.h"

#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <thread>
#include <vector>

namespace relay
{
    // Runs the io_context, as the io thread of asio programs does.
    class IoRunner
    {
    public:
        explicit IoRunner(boost::asio::io_context& io) : m_io(io) {}
        void run() { m_io.run(); }

    private:
        boost::asio::io_context& m_io;
    };

    // Asks the server for a report every second, on the server's thread.
    class StatsPoster
    {
    public:
        StatsPoster(boost::asio::io_context& io, Server& server) : m_io(io), m_server(server) {}

        void run(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                std::this_thread::sleep_for(std::chrono::seconds(1));
                boost::asio::post(m_io, [this] { m_server.report("stats"); });
            }
        }

    private:
        boost::asio::io_context& m_io;
        Server& m_server;
    };

    // A client with blocking calls: sends a line, reads the answer.
    class LineClient
    {
    public:
        LineClient(int id, unsigned short port, int intervalMs) : m_id(id), m_port(port), m_intervalMs(intervalMs) {}

        void run(const std::atomic<bool>& stop)
        {
            boost::asio::io_context io;
            tcp::socket socket(io);
            boost::system::error_code error;
            socket.connect(tcp::endpoint(boost::asio::ip::make_address("127.0.0.1"), m_port), error);
            if (error)
                return;
            boost::asio::streambuf reply;
            for (int n = 0; !stop; ++n)
            {
                const std::string line = "client " + std::to_string(m_id) + " line " + std::to_string(n) + "\n";
                boost::asio::write(socket, boost::asio::buffer(line), error);
                boost::asio::read_until(socket, reply, '\n', error);
                if (error)
                    return;
                reply.consume(reply.size());
                std::this_thread::sleep_for(std::chrono::milliseconds(m_intervalMs));
            }
        }

    private:
        int m_id;
        unsigned short m_port;
        int m_intervalMs;
    };
}

// "--port 47125": a second copy next to a running one (its port would be taken).
static unsigned short portOf(int argc, char** argv, unsigned short fallback)
{
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--port")
            return static_cast<unsigned short>(std::atoi(argv[i + 1]));
    return fallback;
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    const unsigned short port = portOf(argc, argv, 47124);
    // "--start-delay 10": main waits before it starts the threads (to attach before they start).
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--start-delay")
            std::this_thread::sleep_for(std::chrono::duration<double>(std::atof(argv[i + 1])));
    std::printf("asio_app: boost %d.%d, port %u, %.0f s\n", BOOST_VERSION / 100000, BOOST_VERSION / 100 % 1000, port, runtime);

    boost::asio::io_context io;
    relay::Server server(io, port);
    relay::IoRunner runner(io);
    relay::StatsPoster stats(io, server);
    std::atomic<bool> stop{ false };

    std::thread ioThread([&] { runner.run(); });
    std::thread statsThread([&] { stats.run(stop); });
    std::vector<relay::LineClient> clients;
    for (int i = 0; i < 3; ++i)
        clients.emplace_back(i, port, 120 + 80 * i);
    std::vector<std::thread> clientThreads;
    for (auto& c : clients)
        clientThreads.emplace_back([&c, &stop] { c.run(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    for (auto& t : clientThreads)
        t.join();
    statsThread.join();
    io.stop();
    ioThread.join();
    return 0;
}
