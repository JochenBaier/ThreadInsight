# AddressSanitizer regression test

`asan_test.cpp` has functions with many stack frame shapes (redzones, `alloca`, 64-byte alignment, a large frame,
try/catch, recursion, a lambda in a `std::function`) called from four threads. `build.cmd` builds it with
`/fsanitize=address /Gh /GH`, Debug and optimized.

`Check-Asan.ps1` builds it and the runtime with ASan (below) and runs them under the viewer, with some of the test programs
(about two minutes; needs `build\Check` and `build\kinds`):

    powershell -ExecutionPolicy Bypass -File tests\asan\Check-Asan.ps1

Each must exit with code 0 without a report, and the viewer must have read its events. An earlier runtime crashed here within seconds in
`RtlVirtualUnwind` (from `compute_entry_offset`): MSVC uses **r13** as the frame register in sanitized functions with
`alloca` or alignment, and the stub passed only `rbp` to the unwinder.

## The runtime itself with ASan (`build-runtime.cmd`)

`build-runtime.cmd` builds `ThreadInsightRuntime.dll` with `/fsanitize=address` into `build\asan\asan-runtime` (with the sanitizer's
DLL), with the C runtime linked in as in the one that ships. Copied next to a hooked program, it checks the runtime's own
memory use: `Check-Asan.ps1` does this with `asan_rel`, `burst` and `shortthreads` (many threads that end), `plant` (locks,
thread pools) and `exceptions`.

Found with it: `burst` and `shortthreads` crashed in `lv::os_enter` at a thread's very end. ASan's thread-exit handling
still makes hooked calls after Windows freed the thread's thread-local storage (its TLS array is null), and the hooks
read their `thread_local` state. The hooks now check for it first (`tls_ready` in lv_runtime.cpp).
