# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# The thread tree: a click on a thread shows its box, a second click closes it, a third shows it again.
param(
	[string]$Viewer = (Join-Path $PSScriptRoot '..\..\..\build\Check\ThreadInsight.exe'),
	[string]$Bin = (Join-Path $PSScriptRoot '..\..\..\build\kinds\Debug')
)
$ErrorActionPreference = 'Stop' # a missing viewer or program is a failure
$log = Join-Path $env:TEMP 'threadinsight-testclick.log'
$before = if (Test-Path $log) { @(Get-Content $log).Count } else { 0 }
$viewerProcess = Start-Process (Resolve-Path $Viewer).Path -ArgumentList "--wait --after 9 --snapshot `"$env:TEMP\threadinsight-threadclick.png`" --test-click-kind `"row:Player::run@5,6,7`"" -PassThru -WindowStyle Hidden
$waiting = $null # until the viewer waits: then the program
for ($w = 0; $w -lt 300 -and -not [System.Threading.EventWaitHandle]::TryOpenExisting('Local\ThreadInsight_WaitingViewer', [ref]$waiting); $w++) { Start-Sleep -Milliseconds 100 }
if ($waiting) { $waiting.Dispose() }
Start-Sleep -Milliseconds 500
$program = Start-Process (Join-Path (Resolve-Path $Bin).Path 'pong.exe') -ArgumentList '--runtime 14' -PassThru -WindowStyle Hidden
$viewerProcess.WaitForExit(40000) | Out-Null
foreach ($p in $viewerProcess, $program) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -ErrorAction SilentlyContinue } }
$boxes = (@(Get-Content $log -ErrorAction SilentlyContinue) | Select-Object -Skip $before | ForEach-Object { if ($_ -match ', box (\w+)') { $Matches[1] } }) -join ' '
if ($boxes -eq 'True False True') { 'PASS  a click shows the box, the next one closes it, the third shows it' } else { "FAIL  box after each click: $boxes (expected: True False True)"; exit 1 }
