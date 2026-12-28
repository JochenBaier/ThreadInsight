// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

/* The program's C callbacks for the library's fetches (called on the library's thread). */
#include "on_article.h"

static void StoreValue(struct Reader* reader, int article, int value)
{
    reader->last_article = article;
    reader->last_value = value;
}

void OnArticle(FeedHandle handle, int article, int value, void* user)
{
    struct Reader* reader = (struct Reader*)user;
    (void)handle;
    StoreValue(reader, article, value);
    SetEvent(reader->done);
}

/* A callback that only stores the value and raises a flag (no OS call). */
void OnArticleQuiet(FeedHandle handle, int article, int value, void* user)
{
    struct Reader* reader = (struct Reader*)user;
    (void)handle;
    StoreValue(reader, article, value);
    InterlockedExchange(&reader->ready, 1);
}
