// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// frame: a framework's WinMain, built without hooks as MFC's or Qt's is: it calls the program (frameapp).

#include <windows.h>

int Program();

int WINAPI WinMain(HINSTANCE, HINSTANCE, LPSTR, int) { return Program(); }
