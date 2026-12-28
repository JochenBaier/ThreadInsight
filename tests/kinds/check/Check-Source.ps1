# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# Go to source: every Windows call (WaitForSingleObject, SetEvent, WriteFile, ...) opens the program's own function that makes
# it: in the boxes (jobqueue) and in the static initialization window, also through library code (staticio reads with
# std::ifstream).
param(
	[string]$Viewer = (Join-Path $PSScriptRoot '..\..\..\build\Check\ThreadInsight.exe'),
	[string]$Bin = (Join-Path $PSScriptRoot '..\..\..\build\kinds\Debug'),
	[string]$Out = (Join-Path $env:TEMP 'threadinsight-source')
)
$ErrorActionPreference = 'Stop' # a missing viewer or program is a failure
$Viewer = (Resolve-Path $Viewer).Path
$Bin = (Resolve-Path $Bin).Path
New-Item -ItemType Directory -Force $Out | Out-Null
Remove-Item "$Out\*.txt" -ErrorAction SilentlyContinue
$log = Join-Path $env:TEMP 'threadinsight-testselect.log'
$failed = 0
function Test-Lines([string]$name, [string[]]$lines, [string[]]$has) {
	$bad = @($lines -match '-> none' ) + @($has | Where-Object { -not ($lines -match $_) } | ForEach-Object { "missing: $_" })
	if ($lines.Count -gt 0 -and $bad.Count -eq 0) { "PASS  ${name}: $($lines.Count) calls" } else { $script:failed++; "FAIL  ${name}: $($bad -join ' | ')" }
}
function Start-Pair([string]$app, [string]$options) {
	$viewerProcess = Start-Process $Viewer -ArgumentList "--wait --after 9 --snapshot `"$Out\$app.png`" $options" -PassThru -WindowStyle Hidden
	$waiting = $null # until the viewer waits: then the program
	for ($w = 0; $w -lt 300 -and -not [System.Threading.EventWaitHandle]::TryOpenExisting('Local\ThreadInsight_WaitingViewer', [ref]$waiting); $w++) { Start-Sleep -Milliseconds 100 }
	if ($waiting) { $waiting.Dispose() }
	Start-Sleep -Milliseconds 500
	$program = Start-Process "$Bin\$app.exe" -ArgumentList '--runtime 14' -PassThru -WindowStyle Hidden
	$viewerProcess.WaitForExit(40000) | Out-Null
	foreach ($p in $viewerProcess, $program) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -ErrorAction SilentlyContinue } }
}
$before = if (Test-Path $log) { @(Get-Content $log).Count } else { 0 }
Start-Pair 'jobqueue' '--stacks-all-boxes --stacks-open-all --test-select "7;;;Sources"'
$lines = @((@(Get-Content $log -ErrorAction SilentlyContinue) | Select-Object -Skip $before) -replace '^.* sources: ' -split '; ' -ne '')
Test-Lines 'the boxes' $lines 'WaitForSingleObject -> JobQueue::pop main\.cpp:[1-9]', 'SetEvent -> Spooler::run main\.cpp:[1-9]'
Start-Pair 'staticio' '--init-exit-picture'
$lines = @(Get-Content "$Out\staticio_initexit.txt" -ErrorAction SilentlyContinue)
Test-Lines 'static initialization' $lines 'CreateFileW in basic_filebuf::open -> loadCatalog main\.cpp:[1-9]', 'CreateFileW in Settings::load -> Settings::load main\.cpp:[1-9]'
exit $failed
