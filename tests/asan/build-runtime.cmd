@echo off
rem SPDX-License-Identifier: MIT
rem Copyright (c) 2026 Jochen Baier

rem Builds the runtime itself with AddressSanitizer into build\asan\asan-runtime (same sources and flags as
rem src\ThreadInsight.Runtime\build.cmd, plus /fsanitize=address), with the sanitizer's DLL next to it. Copy both next to a
rem hooked program (built with or without ASan) and run it under a viewer: it must end with exit code 0, no report.
rem It found a crash at a thread's very end (no TLS any more) in burst and shortthreads; see lv_runtime.cpp, tls_ready.
setlocal
call "%~dp0..\..\src\find-vs.cmd" || exit /b 1
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1 || exit /b 1
for %%I in ("%~dp0..\..") do set ROOT=%%~fI
set S=%ROOT%\src\ThreadInsight.Runtime
set R=%ROOT%\build\asan\asan-runtime
if not exist "%R%" mkdir "%R%"
cd /d "%R%"
ml64 /nologo /c /Fo lv_hooks_asm.obj "%S%\lv_hooks.asm" || exit /b 1
cl /nologo /O2 /EHsc /std:c++20 /Zi /MT /W3 /fsanitize=address /LD "%S%\lv_runtime.cpp" "%S%\lv_os.cpp" lv_hooks_asm.obj /Fe:ThreadInsightRuntime.dll /link /DEBUG /DEF:"%S%\lv_runtime.def" /PDB:ThreadInsightRuntime.pdb /INCREMENTAL:NO || exit /b 1
for %%F in ("%VCToolsInstallDir%bin\Hostx64\x64\clang_rt.asan_dynamic-x86_64.dll") do copy /y %%F . >nul || exit /b 1
echo Built %R%\ThreadInsightRuntime.dll (with ASan) and the sanitizer runtime.
