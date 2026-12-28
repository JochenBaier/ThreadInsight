// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// A program without hooks that loads one DLL with hooks (plugins\filter.dll), as a host with a plugin. It has no
// ThreadInsight of its own: the runtime comes with the DLL, from the DLL's folder.
// --quiet: only the DLL's own thread runs code of it, the exe's threads never call into it (main only loads it).
// --slow: the DLL's global object takes 7 s, then the exe's threads call into the DLL.
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <string_view>
#include <thread>

#include <windows.h>

namespace
{
	int (*g_apply)(int);

	int Next(int value) { return g_apply(value); }
}

int main(int argc, char** argv)
{
	int seconds = 30;
	for (int i = 1; i + 1 < argc; ++i)
		if (std::string_view(argv[i]) == "--runtime")
			seconds = std::atoi(argv[i + 1]);
	bool quiet = false;
	for (int i = 1; i < argc; ++i)
		if (std::string_view(argv[i]) == "--quiet")
			quiet = true;
		else if (std::string_view(argv[i]) == "--slow")
			SetEnvironmentVariableA("FILTER_LOAD_MS", "7000");

	wchar_t path[MAX_PATH];
	GetModuleFileNameW(nullptr, path, MAX_PATH);
	*(wcsrchr(path, L'\\') + 1) = 0;
	wcscat_s(path, L"plugins\\filter.dll");
	const HMODULE plugin = LoadLibraryExW(path, nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
	if (!plugin)
	{
		std::printf("plugins\\filter.dll not loaded: %lu\n", GetLastError());
		return 1;
	}
	g_apply = reinterpret_cast<int (*)(int)>(GetProcAddress(plugin, "Filter_Apply"));
	const auto each = reinterpret_cast<void (*)(int (*)(int))>(GetProcAddress(plugin, "Filter_Each"));
	const auto start = reinterpret_cast<void (*)()>(GetProcAddress(plugin, "Filter_Start"));
	if (quiet)
	{
		std::thread(start).join();
		Sleep(seconds * 1000);
		ExitProcess(0);
	}
	start();

	std::thread([] { for (;; Sleep(10)) g_apply(1); }).detach(); // calls into the DLL
	std::thread([] { for (;;) Sleep(10); }).detach(); // never does: not shown
	for (const auto end = std::chrono::steady_clock::now() + std::chrono::seconds(seconds); std::chrono::steady_clock::now() < end; Sleep(10))
		each(Next);
	ExitProcess(0);
}
