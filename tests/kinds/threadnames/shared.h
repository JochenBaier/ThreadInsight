// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once
// threadnames: a function of a header: main.cpp and old.cpp each have a copy of it, which the page shows as one.

void cc_note(int i);

static __declspec(noinline) void cc_header(int i)
{
    try
    {
        throw i;
    }
    catch (int)
    {
        cc_note(i);
    }
}
