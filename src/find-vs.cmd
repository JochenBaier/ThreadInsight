@echo off
rem SPDX-License-Identifier: MIT
rem Copyright (c) 2026 Jochen Baier

rem Sets VSDIR to the folder of the newest Visual Studio 2022 with the C++ tools, whatever its edition and drive. For the
rem other scripts here: call it after setlocal.
set VSDIR=
set "PATH=%PATH%;%ProgramFiles(x86)%\Microsoft Visual Studio\Installer"
for /f "usebackq delims=" %%I in (`vswhere -latest -version [17.0^,18.0^) -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2^>nul`) do set "VSDIR=%%I"
if defined VSDIR exit /b 0
echo Visual Studio 2022 with the C++ tools was not found. See BUILD.md. 1>&2
exit /b 1
