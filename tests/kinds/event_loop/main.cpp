// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// event_loop: a single-threaded server. One thread runs a select() loop that accepts clients,
// answers their lines and greets them once a second (a timer). Three client threads, as other
// programs would be, send lines with blocking send/recv.

#include "echo_server.h"
#include "load_client.h"
#include "work_queue.h"

#include <chrono>
#include <cstdio>
#include <thread>
#include <vector>

int main(int argc, char** argv)
{
    const double runtime = kinds::runtimeSeconds(argc, argv, 30);
    const unsigned short port = 47123;
    std::printf("event_loop: port %u, %.0f s\n", port, runtime);

    net::WinsockSession winsock;
    std::atomic<bool> stopLoop{ false };
    std::atomic<bool> stopClients{ false };
    net::EventLoop loop;
    net::EchoServer server(loop, port);
    std::thread loopThread([&] { loop.run(stopLoop); });

    std::vector<net::LoadClient> clients;
    for (int i = 0; i < 3; ++i)
        clients.emplace_back(i, port, 150 + 100 * i);
    std::vector<std::thread> clientThreads;
    for (auto& c : clients)
        clientThreads.emplace_back([&c, &stopClients] { c.run(stopClients); });

    std::this_thread::sleep_for(std::chrono::duration<double>(runtime));
    stopClients = true;
    for (auto& t : clientThreads)
        t.join();
    stopLoop = true; // the loop sees it after its next select() timeout (at most 1 s)
    loopThread.join();
    return 0;
}
