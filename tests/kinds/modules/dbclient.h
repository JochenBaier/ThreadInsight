// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// dbclient.dll: a database client in a DLL of its own. The program calls
// db::Client::fetchRows() from its threads; a job goes to the client's worker thread (started and
// named "DbWorker" inside the DLL), which does it and signals the caller.
#pragma once

#ifdef DBCLIENT_EXPORTS
#define DBCLIENT_API __declspec(dllexport)
#else
#define DBCLIENT_API __declspec(dllimport)
#endif

namespace db
{
    class DBCLIENT_API Client
    {
    public:
        Client();
        ~Client();
        Client(const Client&) = delete;
        Client& operator=(const Client&) = delete;

        // Fetches n rows; returns when the worker has done it.
        int fetchRows(int n);

    private:
        struct Impl;
        Impl* m_impl;
    };
}
