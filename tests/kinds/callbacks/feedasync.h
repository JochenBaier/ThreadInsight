// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

/* feedasync: a C library that fetches articles of a news feed asynchronously. Built WITHOUT
   ThreadInsight: a third-party library. The program sets a C callback, then starts a fetch; the
   library does the fetch on its own thread (or a thread pool's) and calls the callback there. */
#pragma once
#ifdef FEEDASYNC_EXPORTS
#define FEEDASYNC_API __declspec(dllexport)
#else
#define FEEDASYNC_API __declspec(dllimport)
#endif
#ifdef __cplusplus
extern "C" {
#endif
typedef struct FeedConnection* FeedHandle;
typedef void (*FeedArticleDone)(FeedHandle handle, int article, int value, void* user);

FEEDASYNC_API FeedHandle FeedOpen(int pool);   /* pool: callbacks from the Windows thread pool, else from the library's own thread */
FEEDASYNC_API void FeedSetCallback(FeedHandle handle, FeedArticleDone callback, void* user);
FEEDASYNC_API int FeedFetchAsync(FeedHandle handle, int article); /* returns at once; the callback follows */
FEEDASYNC_API void FeedClose(FeedHandle handle);
#ifdef __cplusplus
}
#endif
