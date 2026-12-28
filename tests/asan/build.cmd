@echo off
rem SPDX-License-Identifier: MIT
rem Copyright (c) 2026 Jochen Baier

rem Builds the AddressSanitizer regression test into build\asan: hooked (/Gh /GH) code compiled with /fsanitize=address,
rem in Debug and optimized, and runs both under the viewer's hooks (run ThreadInsight with --wait first, or let a snapshot
rem run attach). MSVC takes r13 (not rbp) as the frame register in sanitized functions with alloca or alignment; a hook
rem that gives the unwinder only rbp crashed in RtlVirtualUnwind (boost::asio::ip::make_address).
rem Needs build\integration\ThreadInsightRuntime.dll/.lib (src\ThreadInsight.Runtime\build.cmd) and the sanitizer runtime next to the
rem exes (copied below).
setlocal
call "%~dp0..\..\src\find-vs.cmd" || exit /b 1
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1 || exit /b 1
for %%I in ("%~dp0..\..") do set ROOT=%%~fI
set R=%ROOT%\build\asan
if not exist "%R%" mkdir "%R%"
copy /y "%ROOT%\build\integration\ThreadInsightRuntime.dll" "%R%" >nul || exit /b 1
copy /y "%ROOT%\build\integration\ThreadInsightRuntime.lib" "%R%" >nul || exit /b 1
for %%F in ("%VCToolsInstallDir%bin\Hostx64\x64\clang_rt.asan_dynamic-x86_64.dll") do copy /y %%F "%R%" >nul || exit /b 1
cd /d "%R%"
cl /nologo /EHsc /std:c++20 /Zi /Od /MD /fsanitize=address /Gh /GH "%~dp0asan_test.cpp" /Fe:asan_dbg.exe /link /INCREMENTAL:NO ThreadInsightRuntime.lib || exit /b 1
cl /nologo /EHsc /std:c++20 /Zi /O2 /MD /fsanitize=address /Gh /GH "%~dp0asan_test.cpp" /Fe:asan_rel.exe /link /INCREMENTAL:NO ThreadInsightRuntime.lib || exit /b 1
echo Built %R%\asan_dbg.exe and asan_rel.exe: each must end with "done" and exit code 0 while a viewer is attached.
