@echo off
rem SPDX-License-Identifier: MIT
rem Copyright (c) 2026 Jochen Baier

rem Builds the extension with all that is in it (the runtime, the viewer in Release): build\dist\ThreadInsight.vsix.
rem   build-vsix.cmd          with the version in source.extension.vsixmanifest
rem   build-vsix.cmd 1.0.0    sets this version first, for the extension and the viewer
rem Visual Studio updates an installed extension only to a higher version.
rem What it needs: BUILD.md.
setlocal
call "%~dp0..\find-vs.cmd" || exit /b 1
dotnet --list-sdks 2>nul | findstr /b "10\." >nul || (echo The .NET 10 SDK was not found. See BUILD.md. 1>&2 & exit /b 1)
set MSB="%VSDIR%\MSBuild\Current\Bin\MSBuild.exe"
cd /d "%~dp0"
set NEW=%~1
rem The manifest is UTF-8 with a BOM: read and written as bytes. (\x22: a quote, which cmd would take for its own.)
powershell -NoProfile -Command "$f = Join-Path (Get-Location) 'source.extension.vsixmanifest'; $t = [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($f)); $p = '(?<=<Identity Id=\x22.*?\x22 Version=\x22)[0-9.]+'; if ($env:NEW) { if ($env:NEW -notmatch '^\d+\.\d+\.\d+$') { Write-Host 'The version must look like 1.0.0'; exit 1 }; $t = [regex]::Replace($t, $p, $env:NEW); [IO.File]::WriteAllBytes($f, [Text.Encoding]::UTF8.GetBytes($t)) }; $v = [regex]::Match($t, $p).Value; if (-not $v) { Write-Host 'No version found in the manifest'; exit 1 }; Write-Host ('Version ' + $v)" || exit /b 1
call ..\ThreadInsight.Runtime\build.cmd || exit /b 1
dotnet build ..\ThreadInsight.App\ThreadInsight.App.csproj -c Release -v q -nologo || exit /b 1
%MSB% ThreadInsight.Vsix.csproj -restore -t:Rebuild -p:Configuration=Release -v:m -nologo || exit /b 1
if not exist ..\..\build\dist mkdir ..\..\build\dist
copy /y ..\..\build\bin\ThreadInsight.Vsix\Release\net472\ThreadInsight.Vsix.vsix ..\..\build\dist\ThreadInsight.vsix >nul || exit /b 1
for %%I in (..\..\build\dist\ThreadInsight.vsix) do echo Build OK: %%~fI
