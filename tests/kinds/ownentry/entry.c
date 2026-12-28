// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// ownentry's entry point (/ENTRY:OwnEntryStartup), like Godot's ShimMainCRTStartup: checks something, then calls the
// C runtime's start (not hooked), which runs the global objects and main. Compiled with the hooks like the rest.
#include <windows.h>

extern int mainCRTStartup(void);

static int CpuHasSse2(void)
{
    return IsProcessorFeaturePresent(PF_XMMI64_INSTRUCTIONS_AVAILABLE);
}

int OwnEntryStartup(void)
{
    if (!CpuHasSse2())
        return 1;
    return mainCRTStartup();
}
