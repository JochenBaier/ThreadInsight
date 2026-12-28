// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// quietdeep: a library without hooks (no ThreadInsight in its project) that catches what the program's function throws, and then
// calls it again deeper on the stack than the call that threw: by its place alone that one looks like the caller.
#include "quiet.h"

namespace
{
    __declspec(noinline) void Large(void (*call)(int))
    {
        volatile char room[3000];
        room[0] = 1;
        call(3);
        room[1] = room[0];
    }

    __declspec(noinline) void Small(void (*call)(int))
    {
        volatile char room[200];
        room[0] = 1;
        call(3);
        room[1] = room[0];
    }
}

void quiet_calls(void (*call)(int), int throws, bool large)
{
    call(0);
    try
    {
        call(throws);
    }
    catch (int)
    {
    }
    if (large)
        Large(call);
    else
        Small(call);
}
