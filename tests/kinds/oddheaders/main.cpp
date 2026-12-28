// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// Loads DLLs whose headers are not as usual, as other companies' DLLs with copy protection have them: hidden or erased
// once loaded, or shorter than the linker writes them. Each from a folder of its own and from beside the program. The
// runtime looks at every module when a DLL loads: the program must not notice. Exit code 0: it did not.
#include <cstdio>
#include <cstring>
#include <fstream>
#include <iterator>
#include <string>
#include <vector>

#include <windows.h>

namespace
{
	enum class Odd { usual, hidden, erased, one_directory };

	std::string folder()
	{
		char path[MAX_PATH];
		GetModuleFileNameA(nullptr, path, MAX_PATH);
		*(std::strrchr(path, '\\') + 1) = 0;
		return path;
	}

	// Any exception, also one that is caught: a crash handler of the program would report it.
	LONG CALLBACK on_exception(EXCEPTION_POINTERS* e)
	{
		if (e->ExceptionRecord->ExceptionCode == EXCEPTION_ACCESS_VIOLATION)
		{
			std::puts("FAILED: access violation");
			std::fflush(stdout);
			TerminateProcess(GetCurrentProcess(), 1);
		}
		return EXCEPTION_CONTINUE_SEARCH;
	}

	bool load(const std::string& file, Odd odd)
	{
		std::ifstream in(folder() + "feedasync.dll", std::ios::binary);
		std::vector<char> bytes{ std::istreambuf_iterator<char>(in), {} };
		if (bytes.empty())
			return false;
		auto nt = reinterpret_cast<IMAGE_NT_HEADERS*>(bytes.data() + reinterpret_cast<IMAGE_DOS_HEADER*>(bytes.data())->e_lfanew);
		if (odd == Odd::one_directory) // what follows it is no directory: here an address far outside
		{
			nt->OptionalHeader.NumberOfRvaAndSizes = 1;
			nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT] = { 0x7ffffff0, 40 };
		}
		std::ofstream(file, std::ios::binary).write(bytes.data(), static_cast<std::streamsize>(bytes.size()));
		// Its imports are not resolved without a directory: not to be run then.
		const HMODULE dll = LoadLibraryExA(file.c_str(), nullptr, odd == Odd::one_directory ? DONT_RESOLVE_DLL_REFERENCES : 0);
		if (!dll)
			return false;
		DWORD old;
		if (odd == Odd::hidden)
			VirtualProtect(dll, 4096, PAGE_NOACCESS, &old);
		if (odd == Odd::erased && VirtualProtect(dll, 4096, PAGE_READWRITE, &old))
			std::memset(dll, 0, 4096);
		// The runtime looks at all modules again.
		if (const HMODULE another = LoadLibraryA("version.dll"))
			FreeLibrary(another);
		if (odd == Odd::hidden)
			VirtualProtect(dll, 4096, old, &old);
		return true;
	}
}

int main()
{
	AddVectoredExceptionHandler(1, on_exception);
	const std::string beside = folder(), apart = beside + "odd\\";
	CreateDirectoryA(apart.c_str(), nullptr);
	const char* names[] = { "usual", "hidden", "erased", "one_directory" };
	for (int i = 0; i < 4; ++i)
		for (const std::string& where : { apart, beside })
			if (!load(where + "odd_" + names[i] + ".dll", static_cast<Odd>(i)))
			{
				std::printf("FAILED: %s in %s not loaded: %lu\n", names[i], where.c_str(), GetLastError());
				return 1;
			}
	std::puts("ok");
	std::fflush(stdout);
	TerminateProcess(GetCurrentProcess(), 0); // (not what Windows does with such DLLs at the end)
}
