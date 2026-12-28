// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once
// One of this name in legacy.cpp, too: two classes, each only its file's (hide one: the other stays). This one's methods are in
// two files, here and in dbclient.cpp: one class all the same.
namespace
{
    class Meter
    {
    public:
        void tick() { ++m_ticks; }
        void rest();

    private:
        long m_ticks = 0;
    };
}
