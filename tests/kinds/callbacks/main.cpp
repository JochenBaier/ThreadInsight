// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// callbacks: threads fetch articles of a news feed through a C library that works asynchronously:
// they set a C callback (OnArticle), start the fetch (FeedFetchAsync) and wait for the callback,
// which the library calls on its own thread when the article is there. A third
// thread's callback only sets a flag (no OS call), polled by its reader.
//   --pool       the library calls back from the Windows thread pool instead of its own thread
//   --runtime N  seconds to run (default 3600)
#include "on_article.h"

#include <windows.h>

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <thread>
#include <vector>

namespace
{
    volatile bool g_stop = false;

    int Process(const Reader& reader)
    {
        int sum = 0;
        for (int i = 0; i < 1000; ++i)
            sum += (reader.last_value + i) % 7;
        return sum;
    }

    // Fetches with a callback that signals an event.
    void ReadArticles(FeedHandle feed, Reader& reader, int first)
    {
        for (int v = first; v < first + 3; ++v)
        {
            FeedFetchAsync(feed, v);
            WaitForSingleObject(reader.done, 1000);
            Process(reader);
        }
    }

    void SignalReader(bool pool, int first)
    {
        Reader reader{};
        reader.done = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        FeedHandle feed = FeedOpen(pool ? 1 : 0);
        FeedSetCallback(feed, OnArticle, &reader);
        while (!g_stop)
        {
            ReadArticles(feed, reader, first);
            Sleep(50);
        }
        FeedClose(feed);
        CloseHandle(reader.done);
    }

    // Fetches with a callback that only sets a flag; the reader polls it.
    void PollArticle(FeedHandle feed, Reader& reader, int article)
    {
        InterlockedExchange(&reader.ready, 0);
        FeedFetchAsync(feed, article);
        while (!InterlockedCompareExchange(&reader.ready, 0, 0))
            Sleep(1);
        Process(reader);
    }

    void FlagReader(bool pool)
    {
        Reader reader{};
        FeedHandle feed = FeedOpen(pool ? 1 : 0);
        FeedSetCallback(feed, OnArticleQuiet, &reader);
        while (!g_stop)
        {
            PollArticle(feed, reader, 7);
            Sleep(80);
        }
        FeedClose(feed);
    }
}

int main(int argc, char** argv)
{
    bool pool = false;
    int runtime = 3600;
    for (int i = 1; i < argc; ++i)
        if (!strcmp(argv[i], "--pool"))
            pool = true;
        else if (!strcmp(argv[i], "--runtime") && i + 1 < argc)
            runtime = atoi(argv[++i]);
    printf("callbacks: %s, %d s\n", pool ? "thread pool callbacks" : "library thread callbacks", runtime);
    std::vector<std::thread> threads;
    threads.emplace_back(SignalReader, pool, 1);
    threads.emplace_back(SignalReader, pool, 11);
    threads.emplace_back(FlagReader, pool);
    Sleep(DWORD(runtime) * 1000);
    g_stop = true;
    for (auto& t : threads)
        t.join();
    return 0;
}
