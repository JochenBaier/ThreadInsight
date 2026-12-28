// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// The only module of plainhost with hooks: a plugin in a folder of its own.
#include <atomic>
#include <chrono>
#include <cstdlib>
#include <thread>

#include <windows.h>

namespace filter
{
	std::atomic<int> g_sum;

	int scale(int value) { return value * 3; }

	// A global object: made while the DLL is loaded, gone when it is unloaded or the program ends.
	class Weights
	{
	public:
		Weights()
		{
			load();
			fill();
		}
		~Weights() { g_sum = 0; }

	private:
		// As long as FILTER_LOAD_MS says (plainhost --slow): a file or a server that answers late.
		void load()
		{
			char ms[16];
			if (GetEnvironmentVariableA("FILTER_LOAD_MS", ms, sizeof(ms)))
				Sleep(std::atoi(ms));
		}

		void fill()
		{
			for (int i = 0; i < 16; ++i)
				m_values[i] = scale(i);
		}

		int m_values[16];
	};

	Weights g_weights;

	class Refresher
	{
	public:
		void run()
		{
			for (;;)
				reload();
		}

	private:
		void reload()
		{
			g_sum += scale(1);
			Sleep(20);
		}
	};
}

extern "C" __declspec(dllexport) int Filter_Apply(int value) { return filter::scale(value) + 1; }
extern "C" __declspec(dllexport) void Filter_Each(int (*next)(int))
{
	for (int i = 0; i < 3; ++i)
		filter::g_sum += filter::scale(next(i));
}
extern "C" __declspec(dllexport) void Filter_Start()
{
	std::thread([] { filter::Refresher().run(); }).detach();
}
