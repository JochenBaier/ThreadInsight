// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Jochen Baier

#include "callbacks.h"

namespace plant::util
{
    namespace
    {
        // A C API that takes a callback (like a C library's).
        using Callback = int (*)(int value, void* context);
        int c_api_for_each(int count, Callback callback, void* context)
        {
            int sum = 0;
            for (int i = 0; i < count; ++i)
                sum += callback(i, context);
            return sum;
        }

        // Runs its function when it goes out of scope.
        template <typename F>
        class on_scope_exit_t
        {
        public:
            explicit on_scope_exit_t(F f) : m_f(f) {}
            ~on_scope_exit_t() { m_f(); }

        private:
            F m_f;
        };

        // A lambda at namespace scope, and one kept as a C callback (MSVC calls it through
        // <lambda_…>::<lambda_invoker_cdecl>: this showed as just "::").
        auto g_scale = [](double v) { return v * 1.5; };
        Callback g_onItem = [](int value, void*) { return value + 1; };
    }

    double runCallbacks(int n)
    {
        double total = 0;
        on_scope_exit_t guard([&total] { total += 1; });
        total += c_api_for_each(3, [](int value, void*) { return value * 2; }, nullptr); // a C callback
        total += g_scale(n);
        total += c_api_for_each(2, g_onItem, nullptr);
        auto generic = [](auto x) { return x + 1; };
        total += generic(n) + generic(0.5);
        auto outer = [n] { auto inner = [n] { return n * 3; }; return inner(); };
        total += outer();
        return total;
    }
}
