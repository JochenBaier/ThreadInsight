// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// legacy.dll: an older library that starts its own thread while it loads (a global object's
// constructor), as many libraries do. modules.exe delay-loads it: the first poller that calls
// legacy_read() loads it, so the thread is started in the loader, on that poller's thread.
#pragma once
#ifdef LEGACY_EXPORTS
#define LEGACY_API __declspec(dllexport)
#else
#define LEGACY_API __declspec(dllimport)
#endif

extern "C" LEGACY_API int legacy_read(int row);
