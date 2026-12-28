// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// mail_loop: a thread that looks for new mail again and again. Round after round and without a
// pause it creates a request and does LogIn, fetch (FetchMail), LogOut. Each of these pushes a job
// to a queue and waits on a Windows event until the job is done; the connection thread does the
// socket work (connect and greeting, request and answer, close) and sets the event. A small mail
// server answers on a third thread. With --server-silent-after <seconds> it stops answering (keeps
// the connection open): the connection thread waits in recv, the checking thread for its job.
// With --checkers <n>, n threads check for mail, each with its own connection thread and server (on
// its own port); only the last server goes silent, so one thread of each kind hangs.

#include "work_queue.h"

#include <winsock2.h>
#include <ws2tcpip.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <string>
#include <string_view>
#include <algorithm>
#include <memory>
#include <thread>
#include <vector>

namespace mail
{
    constexpr unsigned short kPort = 47125;

    SOCKET connectToServer(unsigned short port)
    {
        SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
        sockaddr_in address{};
        address.sin_family = AF_INET;
        address.sin_port = htons(port);
        inet_pton(AF_INET, "127.0.0.1", &address.sin_addr);
        if (connect(s, reinterpret_cast<sockaddr*>(&address), sizeof(address)) != 0)
        {
            closesocket(s);
            return INVALID_SOCKET;
        }
        return s;
    }

    // Answers each request after a few milliseconds, like a mail server does.
    class MailServer
    {
    public:
        MailServer(unsigned short port, double silentAfter) : m_port(port), m_silentAfter(silentAfter) {}

        void run(const std::atomic<bool>& stop)
        {
            SOCKET listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
            sockaddr_in address{};
            address.sin_family = AF_INET;
            address.sin_port = htons(m_port);
            inet_pton(AF_INET, "127.0.0.1", &address.sin_addr);
            bind(listener, reinterpret_cast<sockaddr*>(&address), sizeof(address));
            listen(listener, 4);
            while (!stop)
            {
                SOCKET client = accept(listener, nullptr, nullptr);
                if (client == INVALID_SOCKET)
                    break;
                serve(client);
                closesocket(client);
            }
            closesocket(listener);
        }

    private:
        void serve(SOCKET client)
        {
            char request[64];
            while (recv(client, request, sizeof(request), 0) > 0)
            {
                std::this_thread::sleep_for(std::chrono::milliseconds(4)); // the server at work
                if (m_silentAfter > 0 && std::chrono::duration<double>(std::chrono::steady_clock::now() - m_start).count() >= m_silentAfter)
                    continue; // the server does not answer any more
                const char answer[] = "MAIL10=4711";
                send(client, answer, sizeof(answer), 0);
            }
        }

        unsigned short m_port;
        double m_silentAfter;
        std::chrono::steady_clock::time_point m_start = std::chrono::steady_clock::now();
    };

    struct FetchRequest
    {
        explicit FetchRequest(int number) : mail(number) {}
        int mail = 10, offset = 0, size = 4;
        std::string describe() const { return "MAIL" + std::to_string(mail) + "." + std::to_string(offset); }
    };

    // A job for the connection thread; whoever pushed it waits on `done`.
    struct MailJob
    {
        enum class Kind { LogIn, Fetch, LogOut };
        explicit MailJob(Kind k, std::string text = {}) : kind(k), request(std::move(text)), done(CreateEventW(nullptr, TRUE, FALSE, nullptr)) {}
        ~MailJob() { CloseHandle(done); }
        Kind kind;
        std::string request;
        std::string answer;
        bool ok = false;
        HANDLE done;
    };

    // The thread that talks to the mail server: takes jobs from its queue, one after the other.
    class MailConnection
    {
    public:
        explicit MailConnection(unsigned short port) : m_port(port) {}

        void run()
        {
            while (auto job = m_jobs.pop())
            {
                execute(**job);
                SetEvent((*job)->done);
            }
        }

        void submit(MailJob& job) { m_jobs.push(&job); }
        void close() { m_jobs.close(); }

    private:
        void execute(MailJob& job)
        {
            switch (job.kind)
            {
            case MailJob::Kind::LogIn: job.ok = openSession(); break;
            case MailJob::Kind::Fetch: job.ok = exchange(job.request, job.answer); break;
            case MailJob::Kind::LogOut: closeSession(); job.ok = true; break;
            }
        }

        bool openSession()
        {
            m_socket = connectToServer(m_port);
            std::string answer;
            return m_socket != INVALID_SOCKET && exchange("HELLO", answer);
        }

        bool exchange(const std::string& request, std::string& answer)
        {
            send(m_socket, request.c_str(), int(request.size()) + 1, 0);
            char buffer[64] = {};
            if (recv(m_socket, buffer, sizeof(buffer) - 1, 0) <= 0)
                return false;
            answer = buffer;
            return true;
        }

        void closeSession()
        {
            shutdown(m_socket, SD_BOTH);
            closesocket(m_socket);
            m_socket = INVALID_SOCKET;
        }

        kinds::WorkQueue<MailJob*> m_jobs;
        unsigned short m_port;
        SOCKET m_socket = INVALID_SOCKET;
    };

    // The program's view of its mailbox: log in, fetch, log out. Each call pushes a job and waits
    // until the connection thread has done it.
    class Mailbox
    {
    public:
        explicit Mailbox(MailConnection& connection) : m_connection(connection) {}

        bool LogIn()
        {
            MailJob job(MailJob::Kind::LogIn);
            m_connection.submit(job);
            WaitForSingleObject(job.done, INFINITE);
            return job.ok;
        }

        std::string FetchMail(const FetchRequest& request)
        {
            MailJob job(MailJob::Kind::Fetch, request.describe());
            m_connection.submit(job);
            WaitForSingleObject(job.done, INFINITE);
            return decode(job.answer);
        }

        void LogOut()
        {
            MailJob job(MailJob::Kind::LogOut);
            m_connection.submit(job);
            WaitForSingleObject(job.done, INFINITE);
        }

    private:
        std::string decode(const std::string& answer) const { return answer.substr(answer.find('=') + 1); }

        MailConnection& m_connection;
    };

    // The thread that checks for mail.
    class MailChecker
    {
    public:
        explicit MailChecker(MailConnection& connection) : m_connection(connection) {}

        void loop(const std::atomic<bool>& stop)
        {
            while (!stop)
            {
                FetchRequest request(10); // creates a few objects
                Mailbox client(m_connection);
                client.LogIn();
                fetch(client, request);
                client.LogOut();
                account(); // short, no OS call: a step of the loop all the same
                ++m_rounds;
                if (m_rounds % 20 == 0)
                    report(); // now and then, at the end of the round: drawn there, not before the round
            }
        }

        unsigned long long rounds() const { return m_rounds; }

    private:
        void fetch(Mailbox& client, const FetchRequest& request) { m_last = client.FetchMail(request); }
        void report() { std::printf("round %llu, checksum %016llx\n", m_rounds, m_checksum); }
        void account()
        {
            for (char c : m_last)
                m_checksum = m_checksum * 31 + static_cast<unsigned char>(c);
        }

        MailConnection& m_connection;
        std::string m_last;
        unsigned long long m_rounds = 0;
        unsigned long long m_checksum = 0;
    };
}

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    double silentAfter = 0;
    int checkers = 1;
    for (int i = 1; i + 1 < argc; ++i)
        if (std::string_view(argv[i]) == "--server-silent-after")
            silentAfter = std::atof(argv[i + 1]);
        else if (std::string_view(argv[i]) == "--checkers")
            checkers = std::max(1, std::atoi(argv[i + 1]));
    WSADATA wsa;
    WSAStartup(MAKEWORD(2, 2), &wsa);
    std::printf("mail_loop: %d checker(s), ports %u.., %.0f s\n", checkers, mail::kPort, runtime);

    // Per checker: its mail server (only the last one may go silent), its connection thread, its loop.
    std::vector<std::unique_ptr<mail::MailServer>> servers;
    std::vector<std::unique_ptr<mail::MailConnection>> connections;
    std::vector<std::unique_ptr<mail::MailChecker>> loops;
    for (int i = 0; i < checkers; ++i)
    {
        auto port = static_cast<unsigned short>(mail::kPort + i);
        servers.push_back(std::make_unique<mail::MailServer>(port, i == checkers - 1 ? silentAfter : 0));
        connections.push_back(std::make_unique<mail::MailConnection>(port));
        loops.push_back(std::make_unique<mail::MailChecker>(*connections.back()));
    }
    std::atomic<bool> stop{ false };
    std::vector<std::thread> serverThreads, connectionThreads, loopThreads;
    for (auto& server : servers)
        serverThreads.emplace_back([&stop, f = server.get()] { f->run(stop); });
    std::this_thread::sleep_for(std::chrono::milliseconds(200));
    for (auto& connection : connections)
        connectionThreads.emplace_back([c = connection.get()] { c->run(); });
    for (auto& loop : loops)
        loopThreads.emplace_back([&stop, l = loop.get()] { l->loop(stop); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    unsigned long long rounds = 0;
    for (auto& loop : loops)
        rounds += loop->rounds();
    if (silentAfter > 0)
    {
        // A checking thread hangs by now: end the process instead of joining it.
        std::printf("rounds: %llu\n", rounds);
        std::fflush(stdout);
        ExitProcess(0);
    }
    stop = true;
    for (auto& t : loopThreads)
        t.join();
    for (auto& connection : connections)
        connection->close();
    for (auto& t : connectionThreads)
        t.join();
    // Wake each mail server's accept once more so it sees stop.
    for (int i = 0; i < checkers; ++i)
        closesocket(mail::connectToServer(static_cast<unsigned short>(mail::kPort + i)));
    for (auto& t : serverThreads)
        t.join();
    std::printf("rounds: %llu\n", rounds);
    WSACleanup();
    return 0;
}
