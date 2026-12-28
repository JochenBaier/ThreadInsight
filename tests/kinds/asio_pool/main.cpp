// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// asio_pool: one io_context run by three threads (IoPool::run), as asio servers do, with a strand:
//   Clock     a steady_timer every 20 ms, its handler on a strand (OnTick).
//   Producer  a thread posting work to the io_context (Process: about 2 ms of computing).
//   Session   a TCP loopback connection in the same io_context: the client writes a line every 30 ms
//             (OnSent), the server reads it on a strand (OnLine) and answers (OnAnswered); the client
//             reads the answer (OnReply).
//   Beacon    UDP in the same io_context: a datagram every 50 ms to a local receiver (async_send_to:
//             WSASendTo), which reads it (async_receive_from: WSARecvFrom, OnDatagram).
//   --runtime S  seconds to run (default 3600)

#include "work_queue.h"

#include <boost/asio.hpp>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <memory>
#include <string>
#include <thread>
#include <vector>

using boost::asio::ip::tcp;
using boost::asio::ip::udp;
using namespace std::chrono_literals;

namespace pool
{
    class Clock
    {
    public:
        explicit Clock(boost::asio::io_context& io) : m_strand(boost::asio::make_strand(io)), m_timer(m_strand) { Start(); }

    private:
        void Start()
        {
            m_timer.expires_after(20ms);
            m_timer.async_wait([this](const boost::system::error_code& ec) {
                if (!ec)
                    OnTick();
            });
        }
        void OnTick()
        {
            ++m_ticks;
            Start();
        }

        boost::asio::strand<boost::asio::io_context::executor_type> m_strand;
        boost::asio::steady_timer m_timer;
        long long m_ticks = 0;
    };

    long long Process(int n)
    {
        long long sum = 0;
        auto end = std::chrono::steady_clock::now() + 2ms;
        while (std::chrono::steady_clock::now() < end)
            sum += n++ % 5;
        return sum;
    }

    class Producer
    {
    public:
        explicit Producer(boost::asio::io_context& io) : m_io(io) {}
        void Run(const std::atomic<bool>& stop)
        {
            for (int i = 0; !stop; ++i)
            {
                boost::asio::post(m_io, [this, i] { m_sum += Process(i); });
                std::this_thread::sleep_for(10ms);
            }
        }

    private:
        boost::asio::io_context& m_io;
        std::atomic<long long> m_sum{ 0 };
    };

    // The server's side of the loopback connection: reads lines on a strand and answers them.
    class ServerSide : public std::enable_shared_from_this<ServerSide>
    {
    public:
        explicit ServerSide(tcp::socket socket) : m_socket(std::move(socket)) {}
        void Start() { Read(); }

    private:
        void Read()
        {
            auto self = shared_from_this();
            boost::asio::async_read_until(m_socket, m_input, '\n', [self](const boost::system::error_code& ec, std::size_t) {
                if (!ec)
                    self->OnLine();
            });
        }
        void OnLine()
        {
            std::istream in(&m_input);
            std::getline(in, m_line);
            m_answer = "ok " + m_line + "\n";
            auto self = shared_from_this();
            boost::asio::async_write(m_socket, boost::asio::buffer(m_answer), [self](const boost::system::error_code& ec, std::size_t) {
                if (!ec)
                    self->OnAnswered();
            });
        }
        void OnAnswered() { Read(); }

        tcp::socket m_socket;
        boost::asio::streambuf m_input;
        std::string m_line, m_answer;
    };

    class Session
    {
    public:
        explicit Session(boost::asio::io_context& io)
            : m_strand(boost::asio::make_strand(io)), m_acceptor(m_strand, tcp::endpoint(boost::asio::ip::make_address("127.0.0.1"), 0)),
              m_client(m_strand), m_timer(m_strand)
        {
            m_acceptor.async_accept(boost::asio::make_strand(io), [this](const boost::system::error_code& ec, tcp::socket socket) {
                if (!ec)
                    std::make_shared<ServerSide>(std::move(socket))->Start();
            });
            m_client.async_connect(m_acceptor.local_endpoint(), [this](const boost::system::error_code& ec) {
                if (!ec)
                    Send();
            });
        }

    private:
        void Send()
        {
            m_request = "ping " + std::to_string(++m_count) + "\n";
            boost::asio::async_write(m_client, boost::asio::buffer(m_request), [this](const boost::system::error_code& ec, std::size_t) {
                if (!ec)
                    OnSent();
            });
        }
        void OnSent()
        {
            boost::asio::async_read_until(m_client, m_reply, '\n', [this](const boost::system::error_code& ec, std::size_t) {
                if (!ec)
                    OnReply();
            });
        }
        void OnReply()
        {
            m_reply.consume(m_reply.size());
            m_timer.expires_after(30ms);
            m_timer.async_wait([this](const boost::system::error_code& ec) {
                if (!ec)
                    Send();
            });
        }

        boost::asio::strand<boost::asio::io_context::executor_type> m_strand;
        tcp::acceptor m_acceptor;
        tcp::socket m_client;
        boost::asio::steady_timer m_timer;
        boost::asio::streambuf m_reply;
        std::string m_request;
        int m_count = 0;
    };

    // UDP: a sender and a receiver on loopback, asynchronous.
    class Beacon
    {
    public:
        explicit Beacon(boost::asio::io_context& io)
            : m_receiver(io, udp::endpoint(boost::asio::ip::make_address("127.0.0.1"), 0)),
              m_sender(io, udp::endpoint(udp::v4(), 0)), m_timer(io)
        {
            m_target = m_receiver.local_endpoint();
            Receive();
            Send();
        }

    private:
        void Send()
        {
            m_timer.expires_after(50ms);
            m_timer.async_wait([this](const boost::system::error_code& ec) {
                if (ec)
                    return;
                m_out = "beacon " + std::to_string(++m_sent);
                m_sender.async_send_to(boost::asio::buffer(m_out), m_target, [this](const boost::system::error_code&, std::size_t) { Send(); });
            });
        }
        void Receive()
        {
            m_receiver.async_receive_from(boost::asio::buffer(m_in), m_from, [this](const boost::system::error_code& ec, std::size_t n) {
                if (!ec)
                    OnDatagram(n);
                Receive();
            });
        }
        void OnDatagram(std::size_t n) { m_received += n; }

        udp::socket m_receiver, m_sender;
        udp::endpoint m_target, m_from;
        boost::asio::steady_timer m_timer;
        std::string m_out;
        char m_in[64] = {};
        long long m_sent = 0, m_received = 0;
    };

    // One of the threads running the io_context.
    class IoPool
    {
    public:
        explicit IoPool(boost::asio::io_context& io) : m_io(io) {}
        void run() { m_io.run(); }

    private:
        boost::asio::io_context& m_io;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 3600);
    std::printf("asio_pool: %.0f s, one io_context, 3 threads\n", runtime);
    boost::asio::io_context io;
    auto work = boost::asio::make_work_guard(io);
    pool::Clock clock(io);
    pool::Session session(io);
    pool::Beacon beacon(io);
    pool::IoPool runner(io);
    std::vector<std::thread> threads;
    for (int i = 0; i < 3; ++i)
        threads.emplace_back([&] { runner.run(); });
    std::atomic<bool> stop{ false };
    pool::Producer producer(io);
    std::thread producing([&] { producer.Run(stop); });
    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    producing.join();
    work.reset();
    io.stop();
    for (auto& t : threads)
        t.join();
    return 0;
}
