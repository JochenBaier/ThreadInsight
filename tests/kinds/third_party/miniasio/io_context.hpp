// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// miniasio: a tiny stand-in for boost::asio on Windows, header-only like asio, in a third_party
// folder like a vendored library. As in asio, io_context::run() is the loop: it waits in
// GetQueuedCompletionStatus and calls the program's handlers from inside the library.
#pragma once

#include <windows.h>

#include <functional>
#include <memory>

namespace miniasio
{
    class io_context
    {
    public:
        io_context() : m_port(CreateIoCompletionPort(INVALID_HANDLE_VALUE, nullptr, 0, 1)) {}
        ~io_context() { CloseHandle(m_port); }

        // Runs handlers until stop().
        void run()
        {
            while (do_one())
            {
            }
        }

        // Queues a handler; it runs on the thread in run() (PostQueuedCompletionStatus).
        void post(std::function<void()> handler)
        {
            auto* op = new operation{ std::move(handler) };
            PostQueuedCompletionStatus(m_port, 0, 1, reinterpret_cast<LPOVERLAPPED>(op));
        }

        void stop() { PostQueuedCompletionStatus(m_port, 0, 0, nullptr); }

    private:
        struct operation
        {
            std::function<void()> handler;
            void complete() { handler(); }
        };

        bool do_one()
        {
            DWORD bytes = 0;
            ULONG_PTR key = 0;
            LPOVERLAPPED overlapped = nullptr;
            GetQueuedCompletionStatus(m_port, &bytes, &key, &overlapped, INFINITE);
            if (!overlapped)
                return false; // stop()
            std::unique_ptr<operation> op(reinterpret_cast<operation*>(overlapped));
            op->complete();
            return true;
        }

        HANDLE m_port;
    };
}
