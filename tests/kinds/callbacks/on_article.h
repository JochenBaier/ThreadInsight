// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once
#include "feedasync.h"
#include <windows.h>
#ifdef __cplusplus
extern "C" {
#endif
struct Reader
{
    HANDLE done;
    volatile LONG ready;
    int last_article;
    int last_value;
};
void OnArticle(FeedHandle handle, int article, int value, void* user);
void OnArticleQuiet(FeedHandle handle, int article, int value, void* user);
#ifdef __cplusplus
}
#endif
