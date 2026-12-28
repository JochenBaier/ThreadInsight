@echo off
rem SPDX-License-Identifier: MIT
rem Copyright (c) 2026 Jochen Baier

rem Builds ThreadInsightRuntime.dll/.lib/.pdb (x64 Release) from the sources in this folder into build\integration and
rem copies the files of ..\integration next to it: build\integration is then the ready integration folder (the test
rem programs link the runtime from there, the extension takes it from there). Run it again after
rem changing a file in ..\integration too. The runtime has a plain C interface (_penter/_pexit), so one build serves
rem Debug and Release programs. The C runtime is linked in (/MT): the program needs no VC++ redistributable for it, and the
rem hooks' own calls do not go through ucrtbase.dll, whose imports they patch.
setlocal
call "%~dp0..\find-vs.cmd" || exit /b 1
call "%VSDIR%\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1 || exit /b 1
cd /d "%~dp0"
for %%I in ("%~dp0..\..\build") do set B=%%~fI
set OUT=%B%\integration
set OBJ=%B%\obj\runtime
if not exist "%OUT%" mkdir "%OUT%"
if not exist "%OBJ%" mkdir "%OBJ%"
rem The DLL's details in Windows (version.rc), with the extension's version.
powershell -NoProfile -Command "$v = [regex]::Match([IO.File]::ReadAllText((Resolve-Path '..\ThreadInsight.Vsix\source.extension.vsixmanifest')), '(?<=<Identity Id=\x22[^\x22]*\x22 Version=\x22)\d+\.\d+\.\d+').Value; if (-not $v) { Write-Host 'No version found in the extension''s manifest'; exit 1 }; Set-Content -Encoding ascii (Join-Path $env:OBJ 'version.h') ('#define TI_VERSION ' + $v.Replace('.', ',') + ',0'), ('#define TI_VERSION_TEXT \x22' + $v + '\x22').Replace('\x22', [string][char]34)" || exit /b 1
rc /nologo /i "%OBJ%" /fo "%OBJ%\version.res" version.rc || exit /b 1
ml64 /nologo /c /Fo "%OBJ%\lv_hooks_asm.obj" lv_hooks.asm || exit /b 1
rem /GS- (no stack checks), /GL with /LTCG, /Ob3 and /Gw gained nothing measurable: nearly every call takes the paths in
rem lv_hooks.asm. No /arch:AVX: runs on every x64 PC. (Comparing builds: a counted call takes 19 or 37 ns with the same DLL,
rem by where Windows loads the program; measure several copies.)
rem /PDBALTPATH: the DLL names its .pdb without the folder of this PC.
cl /nologo /O2 /EHsc /std:c++20 /Zi /MT /W3 /LD lv_runtime.cpp lv_os.cpp "%OBJ%\lv_hooks_asm.obj" "%OBJ%\version.res" /Fo"%OBJ%\\" /Fd"%OBJ%\lv_runtime_c.pdb" /Fe"%OUT%\ThreadInsightRuntime.dll" /link /DEBUG /INCREMENTAL:NO /OPT:REF /OPT:ICF /DEF:lv_runtime.def /PDB:"%OUT%\ThreadInsightRuntime.pdb" /PDBALTPATH:%%_PDB%% /IMPLIB:"%OUT%\ThreadInsightRuntime.lib" || exit /b 1
rem Empty hooks for programs without the runtime that link a static library with hooks (lv_nohooks.asm).
ml64 /nologo /c /DHOOK_ENTER /Fo "%OBJ%\lv_nohooks_enter.obj" lv_nohooks.asm || exit /b 1
ml64 /nologo /c /Fo "%OBJ%\lv_nohooks_exit.obj" lv_nohooks.asm || exit /b 1
rem It is shipped: without the folder of this PC, which ml64 puts into its objects (no option for it) and lib keeps as given.
powershell -NoProfile -Command "$l = [Text.Encoding]::GetEncoding(28591); foreach ($n in 'enter', 'exit') { $o = $env:OBJ + '\lv_nohooks_' + $n + '.obj'; $t = $l.GetString([IO.File]::ReadAllBytes($o)); [IO.File]::WriteAllBytes($o, $l.GetBytes($t.Replace($o, (Split-Path $o -Leaf).PadRight($o.Length, [char]0)))) }" || exit /b 1
pushd "%OBJ%"
lib /nologo /OUT:"%OUT%\ThreadInsightNoHooks.lib" lv_nohooks_enter.obj lv_nohooks_exit.obj || exit /b 1
popd
copy /y ..\integration\* "%OUT%" >nul || exit /b 1
echo Build OK: %OUT%
