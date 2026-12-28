// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once
#include <windows.h>

// `times` times: `call` on a thread of the pool, what it throws caught by the library; then `after` here.
void quiet_calls(int times, void (*call)(int), void (*after)(int), PTP_CALLBACK_ENVIRON pool);
