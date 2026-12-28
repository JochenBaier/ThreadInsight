// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// chat_iocp: connections to chat servers, served by one I/O thread on a completion port. Each
// connection thread posts a job to the I/O thread (PostQueuedCompletionStatus) and waits on a
// Windows event; the I/O thread sends the request and receives the answer with overlapped I/O and
// sets the event when the answer is in. So the I/O thread's GetQueuedCompletionStatus is woken by
// the connection threads' posts and by the network.
// With --server-stall-after <seconds>, the servers answer once after --server-stall-ms (default
// 5000) instead of 4 ms: the connection threads wait for their answers, the I/O thread for the
// network. Slow, not a deadlock: afterwards everything runs on.

#include "work_queue.h"

#include <winsock2.h>
#include <ws2tcpip.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <memory>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

namespace chat
{
    constexpr unsigned short kPort = 47225;

    // Answers each request after a few milliseconds; once after stallAfter seconds, after stallMs.
    class ChatServer
    {
    public:
        ChatServer(unsigned short port, double stallAfter, int stallMs) : m_port(port), m_stallAfter(stallAfter), m_stallMs(stallMs) {}

        void run()
        {
            SOCKET listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
            sockaddr_in address{};
            address.sin_family = AF_INET;
            address.sin_port = htons(m_port);
            inet_pton(AF_INET, "127.0.0.1", &address.sin_addr);
            bind(listener, reinterpret_cast<sockaddr*>(&address), sizeof(address));
            listen(listener, 4);
            SOCKET client = accept(listener, nullptr, nullptr);
            closesocket(listener);
            char request[64];
            while (recv(client, request, sizeof(request), 0) > 0)
            {
                std::this_thread::sleep_for(std::chrono::milliseconds(stalls() ? m_stallMs : 4));
                const char answer[] = "HELLO=4711";
                send(client, answer, sizeof(answer), 0);
            }
            closesocket(client);
        }

    private:
        bool stalls()
        {
            if (m_stalled || m_stallAfter <= 0 ||
                std::chrono::duration<double>(std::chrono::steady_clock::now() - m_start).count() < m_stallAfter)
                return false;
            m_stalled = true;
            return true;
        }

        unsigned short m_port;
        double m_stallAfter;
        int m_stallMs;
        bool m_stalled = false;
        std::chrono::steady_clock::time_point m_start = std::chrono::steady_clock::now();
    };

    struct Connection;

    // A question; the connection thread that posted it waits on `done`.
    struct ChatJob
    {
        Connection* connection = nullptr;
        std::string request;
        std::string answer;
        HANDLE done = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        ~ChatJob() { CloseHandle(done); }
    };

    // One overlapped operation on a connection's socket.
    struct Operation
    {
        OVERLAPPED overlapped{};
        enum class Kind { Send, Receive } kind;
        WSABUF buffer{};
        char data[64]{};
        ChatJob* job = nullptr;
    };

    struct Connection
    {
        SOCKET socket = INVALID_SOCKET;
        Operation send{ {}, Operation::Kind::Send };
        Operation receive{ {}, Operation::Kind::Receive };
    };

    // The I/O thread: takes posted jobs and socket completions from its completion port.
    class IoThread
    {
    public:
        IoThread() : m_port(CreateIoCompletionPort(INVALID_HANDLE_VALUE, nullptr, 0, 1)) {}

        void attach(Connection& connection)
        {
            CreateIoCompletionPort(reinterpret_cast<HANDLE>(connection.socket), m_port, reinterpret_cast<ULONG_PTR>(&connection), 1);
        }

        void submit(ChatJob& job) { PostQueuedCompletionStatus(m_port, 0, kJobKey, reinterpret_cast<OVERLAPPED*>(&job)); }
        void close() { PostQueuedCompletionStatus(m_port, 0, kCloseKey, nullptr); }

        void run()
        {
            for (;;)
            {
                DWORD bytes = 0;
                ULONG_PTR key = 0;
                OVERLAPPED* overlapped = nullptr;
                GetQueuedCompletionStatus(m_port, &bytes, &key, &overlapped, INFINITE);
                if (key == kCloseKey)
                    return;
                if (key == kJobKey)
                    start(*reinterpret_cast<ChatJob*>(overlapped));
                else
                    completed(*reinterpret_cast<Operation*>(overlapped), bytes);
            }
        }

    private:
        static constexpr ULONG_PTR kJobKey = 1, kCloseKey = 2;

        // A new job: send the request and receive the answer, both overlapped.
        void start(ChatJob& job)
        {
            Connection& c = *job.connection;
            c.send.job = c.receive.job = &job;
            std::copy(job.request.begin(), job.request.end(), c.send.data);
            c.send.buffer = { static_cast<ULONG>(job.request.size() + 1), c.send.data };
            c.send.overlapped = {};
            DWORD sent = 0;
            WSASend(c.socket, &c.send.buffer, 1, &sent, 0, &c.send.overlapped, nullptr);
            c.receive.buffer = { sizeof(c.receive.data) - 1, c.receive.data };
            c.receive.overlapped = {};
            DWORD flags = 0, received = 0;
            WSARecv(c.socket, &c.receive.buffer, 1, &received, &flags, &c.receive.overlapped, nullptr);
        }

        void completed(Operation& operation, DWORD bytes)
        {
            if (operation.kind != Operation::Kind::Receive)
                return;
            operation.job->answer.assign(operation.data, bytes);
            SetEvent(operation.job->done);
        }

        HANDLE m_port;
    };

    // A connection thread: asks its server, round after round.
    class ConnectionThread
    {
    public:
        ConnectionThread(IoThread& io, Connection& connection) : m_io(io), m_connection(connection) {}

        void loop(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                m_last = ask("SAY HELLO");
                ++m_rounds;
            }
        }

        unsigned long long rounds() const { return m_rounds; }

    private:
        // Posts the job to the I/O thread and waits for its answer.
        std::string ask(const std::string& request)
        {
            ChatJob job;
            job.connection = &m_connection;
            job.request = request;
            m_io.submit(job);
            WaitForSingleObject(job.done, INFINITE);
            return job.answer;
        }

        std::string m_last;
        IoThread& m_io;
        Connection& m_connection;
        unsigned long long m_rounds = 0;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    double stallAfter = 0;
    int stallMs = 5000, count = 4;
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--server-stall-after")
            stallAfter = std::atof(argv[i + 1]);
        else if (std::string_view(argv[i]) == "--server-stall-ms")
            stallMs = std::atoi(argv[i + 1]);
        else if (std::string_view(argv[i]) == "--connections")
            count = std::max(1, std::atoi(argv[i + 1]));
    WSADATA wsa;
    WSAStartup(MAKEWORD(2, 2), &wsa);
    std::printf("chat_iocp: %d connection(s), ports %u.., %.0f s\n", count, chat::kPort, runtime);

    std::vector<std::unique_ptr<chat::ChatServer>> servers;
    std::vector<std::thread> serverThreads;
    for (int i = 0; i < count; ++i)
    {
        servers.push_back(std::make_unique<chat::ChatServer>(static_cast<unsigned short>(chat::kPort + i), stallAfter, stallMs));
        serverThreads.emplace_back([f = servers.back().get()] { f->run(); });
    }
    std::this_thread::sleep_for(std::chrono::milliseconds(200));

    chat::IoThread io;
    std::vector<std::unique_ptr<chat::Connection>> connections;
    std::vector<std::unique_ptr<chat::ConnectionThread>> loops;
    for (int i = 0; i < count; ++i)
    {
        auto c = std::make_unique<chat::Connection>();
        c->socket = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_port = htons(static_cast<unsigned short>(chat::kPort + i));
        inet_pton(AF_INET, "127.0.0.1", &address.sin_addr);
        connect(c->socket, reinterpret_cast<sockaddr*>(&address), sizeof(address));
        io.attach(*c);
        loops.push_back(std::make_unique<chat::ConnectionThread>(io, *c));
        connections.push_back(std::move(c));
    }
    std::atomic<bool> stop{ false };
    std::thread ioThread([&io] { io.run(); });
    std::vector<std::thread> connectionThreads;
    for (auto& l : loops)
        connectionThreads.emplace_back([&stop, l = l.get()] { l->loop(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stop = true;
    for (auto& t : connectionThreads)
        t.join();
    io.close();
    ioThread.join();
    unsigned long long rounds = 0;
    for (auto& l : loops)
        rounds += l->rounds();
    for (auto& c : connections)
        closesocket(c->socket);
    for (auto& t : serverThreads)
        t.join();
    std::printf("rounds: %llu\n", rounds);
    WSACleanup();
    return 0;
}
