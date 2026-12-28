// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#define FEEDASYNC_EXPORTS
#include "feedasync.h"

#include <windows.h>

#include <deque>
#include <mutex>

struct FeedConnection
{
    FeedArticleDone callback = nullptr;
    void* user = nullptr;
    bool pool = false;
    std::mutex mutex;
    std::deque<int> requests;
    HANDLE wake = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    HANDLE thread = nullptr;
    volatile bool stop = false;
};

namespace
{
    // The fetch over the network: 3..6 ms.
    int Exchange(int article)
    {
        Sleep(3 + article % 4);
        return article * 10;
    }

    DWORD WINAPI Worker(void* p)
    {
        auto h = static_cast<FeedConnection*>(p);
        SetThreadDescription(GetCurrentThread(), L"FeedAsync");
        while (!h->stop)
        {
            WaitForSingleObject(h->wake, 200);
            for (;;)
            {
                int article;
                {
                    std::lock_guard<std::mutex> lock(h->mutex);
                    if (h->requests.empty())
                        break;
                    article = h->requests.front();
                    h->requests.pop_front();
                }
                int value = Exchange(article);
                if (h->callback)
                    h->callback(h, article, value, h->user);
            }
        }
        return 0;
    }

    struct PoolFetch
    {
        FeedConnection* handle;
        int article;
    };

    void CALLBACK PoolWork(PTP_CALLBACK_INSTANCE, void* p)
    {
        auto r = static_cast<PoolFetch*>(p);
        int value = Exchange(r->article);
        if (r->handle->callback)
            r->handle->callback(r->handle, r->article, value, r->handle->user);
        delete r;
    }
}

extern "C" FeedHandle FeedOpen(int pool)
{
    auto h = new FeedConnection;
    h->pool = pool != 0;
    if (!h->pool)
        h->thread = CreateThread(nullptr, 0, Worker, h, 0, nullptr);
    return h;
}

extern "C" void FeedSetCallback(FeedHandle h, FeedArticleDone callback, void* user)
{
    h->callback = callback;
    h->user = user;
}

extern "C" int FeedFetchAsync(FeedHandle h, int article)
{
    if (h->pool)
        return TrySubmitThreadpoolCallback(PoolWork, new PoolFetch{ h, article }, nullptr) ? 0 : -1;
    {
        std::lock_guard<std::mutex> lock(h->mutex);
        h->requests.push_back(article);
    }
    SetEvent(h->wake);
    return 0;
}

extern "C" void FeedClose(FeedHandle h)
{
    if (h->thread)
    {
        h->stop = true;
        SetEvent(h->wake);
        WaitForSingleObject(h->thread, INFINITE);
        CloseHandle(h->thread);
    }
    CloseHandle(h->wake);
    delete h;
}
