// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// printersim: a stand-in for the printer (built without ThreadInsight): a TCP server that answers each request
// line "17 TEXT" after 2..6 ms with "17 <value>". A thread per connection.
//   --port P  (default 47130)

#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <thread>

namespace
{
    void Serve(SOCKET client)
    {
        std::string buffer;
        char chunk[512];
        unsigned seed = static_cast<unsigned>(client);
        for (;;)
        {
            int n = recv(client, chunk, sizeof(chunk), 0);
            if (n <= 0)
                break;
            buffer.append(chunk, n);
            for (size_t end; (end = buffer.find('\n')) != std::string::npos; buffer.erase(0, end + 1))
            {
                int id = 0;
                char command[32] = {};
                if (sscanf_s(buffer.substr(0, end).c_str(), "%d %31[^\n]", &id, command, static_cast<unsigned>(sizeof(command))) < 1)
                    continue;
                seed = seed * 1103515245u + 12345u;
                Sleep(2 + (seed >> 16) % 5); // the printer at work
                std::string answer = std::to_string(id) + " " + std::to_string(std::strcmp(command, "BEGIN") != 0 && std::strcmp(command, "END") != 0 ? 100 + id % 50 : 1) + "\n";
                send(client, answer.c_str(), static_cast<int>(answer.size()), 0);
            }
        }
        closesocket(client);
    }
}

int main(int argc, char** argv)
{
    int port = 47130;
    for (int i = 1; i + 1 < argc; ++i)
        if (std::strcmp(argv[i], "--port") == 0)
            port = std::atoi(argv[i + 1]);
    WSADATA wsa;
    WSAStartup(MAKEWORD(2, 2), &wsa);
    SOCKET listener = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
    sockaddr_in address = {};
    address.sin_family = AF_INET;
    address.sin_port = htons(static_cast<u_short>(port));
    inet_pton(AF_INET, "127.0.0.1", &address.sin_addr);
    if (bind(listener, reinterpret_cast<sockaddr*>(&address), sizeof(address)) != 0 || listen(listener, 8) != 0)
    {
        std::printf("printersim: port %d not free\n", port);
        return 1;
    }
    std::printf("printersim: listening on 127.0.0.1:%d\n", port);
    for (;;)
    {
        SOCKET client = accept(listener, nullptr, nullptr);
        if (client == INVALID_SOCKET)
            break;
        BOOL noDelay = TRUE;
        setsockopt(client, IPPROTO_TCP, TCP_NODELAY, reinterpret_cast<const char*>(&noDelay), sizeof(noDelay));
        std::thread(Serve, client).detach();
    }
    return 0;
}
