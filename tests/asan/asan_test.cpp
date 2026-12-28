// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

// ASan + hooks: stack frames of many shapes, called from several threads.
#include <array>
#include <cstdio>
#include <cstring>
#include <cstdlib>
#include <malloc.h>
#include <string>
#include <thread>
#include <vector>
#include <functional>
#include <windows.h>

struct error_code { int v = 0; };

__declspec(noinline) bool parse_v4(const char* s, std::array<unsigned char, 4>& out, error_code& ec)
{
    int part = 0, n = 0;
    for (const char* p = s;; ++p)
    {
        if (*p >= '0' && *p <= '9') { part = part * 10 + (*p - '0'); continue; }
        if (n > 3 || part > 255) { ec.v = 22; return false; }
        out[n++] = static_cast<unsigned char>(part);
        part = 0;
        if (*p == 0) break;
        if (*p != '.') { ec.v = 22; return false; }
    }
    return n == 4;
}

// like boost::asio::ip::make_address: locals whose address is taken (redzones), an error_code, a string
__declspec(noinline) unsigned make_address(const std::string& str, error_code& ec)
{
    std::array<unsigned char, 4> bytes{};
    char scope[16] = {};
    std::strncpy(scope, str.c_str(), 15);
    if (!parse_v4(scope, bytes, ec))
        return 0;
    return (bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];
}

__declspec(noinline) int aligned_frame(int x)
{
    alignas(64) char buf[64];
    std::memset(buf, x, sizeof buf);
    return buf[x & 63] + static_cast<int>(reinterpret_cast<uintptr_t>(buf) & 63);
}

__declspec(noinline) int with_alloca(int n)
{
    char* p = static_cast<char*>(_alloca(64 + (n & 63)));
    std::memset(p, n, 64);
    return p[n & 31];
}

__declspec(noinline) int big_frame(int x)
{
    char big[8192];
    std::memset(big, x, sizeof big);
    return big[x & 8191];
}

__declspec(noinline) int with_try(int x)
{
    try
    {
        if (x % 1000 == 999) throw std::string("e");
        std::string s(8, 'x');
        return static_cast<int>(s.size()) + x;
    }
    catch (const std::string&) { return -1; }
}

__declspec(noinline) int recurse(int d)
{
    char pad[48];
    pad[d & 31] = static_cast<char>(d);
    return d == 0 ? pad[0] : recurse(d - 1) + pad[d & 31];
}

__declspec(noinline) int lambda_user(int x)
{
    std::vector<int> v(16, x);
    std::function<int(int)> f = [&v](int i) { return v[i & 15]; };
    return f(x);
}

int main()
{
    Sleep(1500);
    std::vector<std::thread> threads;
    for (int t = 0; t < 4; ++t)
        threads.emplace_back([t] {
            unsigned long long sum = 0;
            for (int i = 0; i < 3'000'000; ++i)
            {
                error_code ec;
                sum += make_address(i % 7 == 0 ? "127.0.0.1" : "10.20.30.40", ec);
                sum += aligned_frame(i) + with_alloca(i) + with_try(i) + recurse(i & 7) + lambda_user(i);
                if ((i & 1023) == 0) sum += big_frame(i);
                if ((i & 0xFFFF) == 0) Sleep(1);
            }
            std::printf("thread %d done %llu\n", t, sum);
        });
    for (auto& th : threads) th.join();
    std::printf("done\n");
}
