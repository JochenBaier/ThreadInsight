# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# Makes the pictures of the Workspace guide (workspace-light.png, workspace-dark.png): the viewer attached to the example
# pong, drawn by the viewer itself. Needs build\kinds (tests\kinds\Build-Programs.ps1) and a display at 200 %.
# Then check the places in ..\GuideDialog.cs against them, and build the viewer.
param([string]$Viewer = (Join-Path $PSScriptRoot '..\..\..\build\Check\ThreadInsight.exe'), [string]$Out = $PSScriptRoot)
$ErrorActionPreference = 'Stop'
$bin = (Resolve-Path "$PSScriptRoot\..\..\..\build\kinds\Debug").Path
$log = Join-Path $env:TEMP 'threadinsight-guide.txt'
if (Test-Path $log) { Remove-Item $log }
$env:DOTNET_SYSTEM_GLOBALIZATION_INVARIANT = '1' # 1,500 on every PC
$env:DOTNET_SYSTEM_GLOBALIZATION_PREDEFINED_CULTURES_ONLY = 'false'
$steps = 'pick Game::run', 'pick Player::run', 'open', 'select Game::run;Game::step', "photo $Out\workspace-light.png", 'theme', "photo $Out\workspace-dark.png"
$v = Start-Process (Resolve-Path $Viewer).Path -ArgumentList "--wait --theme light --window-width 1280 --after 100 --snapshot `"$log.png`" --test-steps `"$log|$($steps -join '|')`"" -PassThru
Start-Sleep 4
$p = Start-Process "$bin\pong.exe" -ArgumentList '--runtime 60' -WorkingDirectory $bin -PassThru -WindowStyle Hidden
$v.WaitForExit(60000) | Out-Null
foreach ($x in $v, $p) { if (-not $x.HasExited) { Stop-Process -Id $x.Id } }
Get-Content $log -Encoding UTF8 | ForEach-Object { $_ -replace ' => state.*' }
