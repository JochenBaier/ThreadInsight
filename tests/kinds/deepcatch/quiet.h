// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#pragma once

// Calls `call` three times: with 0; with `throws`, what it throws caught; with 3, deeper on the stack than the call before.
void quiet_calls(void (*call)(int), int throws, bool large);
