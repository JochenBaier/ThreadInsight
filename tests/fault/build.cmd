@echo off
rem SPDX-License-Identifier: MIT
rem Copyright (c) 2026 Jochen Baier

rem Builds the runtime with test-only allocation failures (LV_FAULT_INJECTION) into build\fault, with copies of
rem shortthreads, burst, plant, manypairs and readiness (tests\kinds, built first into build\kinds). See README.md.
setlocal
call "%~dp0..\..\src\find-vs.cmd" || exit /b 1
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1 || exit /b 1
for %%I in ("%~dp0..\..") do set ROOT=%%~fI
set S=%ROOT%\src\ThreadInsight.Runtime
set R=%ROOT%\build\fault
if not exist "%R%" mkdir "%R%"
cd /d "%R%"
ml64 /nologo /c /Fo lv_hooks_asm.obj "%S%\lv_hooks.asm" || exit /b 1
cl /nologo /O2 /EHsc /std:c++20 /Zi /MD /W3 /DLV_FAULT_INJECTION /LD "%S%\lv_runtime.cpp" "%S%\lv_os.cpp" lv_hooks_asm.obj /Fe:ThreadInsightRuntime.dll /link /DEBUG /DEF:"%S%\lv_runtime.def" /PDB:ThreadInsightRuntime.pdb || exit /b 1
for %%P in (shortthreads burst plant manypairs readiness) do copy /y "%ROOT%\build\kinds\Debug\%%P.exe" . >nul
echo Built %R%\ThreadInsightRuntime.dll with LV_FAULT_INJECTION.
