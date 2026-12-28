# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# Runs programs under AddressSanitizer with the viewer attached from their start: hooked programs built with it
# (asan_test.cpp, Debug and optimized), and the runtime itself built with it (build-runtime.cmd) in programs whose threads
# end all the time, throw, use pools. Each must end by itself with exit code 0 (and with "done" if it says so), without a
# report of ASan, and the viewer must have read its events. Builds both first (-NoBuild: as they are). About two minutes.
#
#   .\Check-Asan.ps1
#   .\Check-Asan.ps1 -Only exceptions,burst
#
# Exit code: how many failed. Needs the test programs (build\kinds, Debug) and the check viewer (build\Check).
param(
	[string[]]$Only,
	[string]$Viewer = "$PSScriptRoot\..\..\build\Check\ThreadInsight.exe",
	[string]$Bin = "$PSScriptRoot\..\..\build\kinds\Debug",
	[string]$Out = "$env:TEMP\threadinsight-asan",
	[switch]$NoBuild
)
$ErrorActionPreference = 'Stop'
$Viewer = (Resolve-Path $Viewer).Path
$Bin = (Resolve-Path $Bin).Path
if (-not $NoBuild) {
	foreach ($build in 'build.cmd', 'build-runtime.cmd') {
		$said = cmd /c "`"$PSScriptRoot\$build`"" 2>&1
		if ($LASTEXITCODE -ne 0) { $said | Select-Object -Last 15; Write-Host "FAIL  $build"; exit 1 }
	}
}
$asan = (Resolve-Path "$PSScriptRoot\..\..\build\asan").Path
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path

# The programs that run with the ASan runtime: copies next to it (in build\asan\with-runtime).
$with = Join-Path $asan 'with-runtime'
New-Item -ItemType Directory -Force $with | Out-Null
Copy-Item "$asan\asan-runtime\*.dll", "$asan\asan-runtime\*.pdb", "$asan\asan_rel.exe", "$asan\asan_rel.pdb" $with
foreach ($program in 'shortthreads', 'burst', 'plant', 'exceptions') { Copy-Item "$Bin\$program.exe", "$Bin\$program.pdb" $with }

$runs = @(
	@{ Name = 'asan_rel'; Exe = "$asan\asan_rel.exe"; Arguments = ''; SaysDone = $true }
	@{ Name = 'asan_dbg'; Exe = "$asan\asan_dbg.exe"; Arguments = ''; SaysDone = $true }
	@{ Name = 'asan_rel_runtime'; Exe = "$with\asan_rel.exe"; Arguments = ''; SaysDone = $true }
	@{ Name = 'shortthreads'; Exe = "$with\shortthreads.exe"; Arguments = '--runtime 8' }
	@{ Name = 'burst'; Exe = "$with\burst.exe"; Arguments = '--seconds 2' }
	@{ Name = 'plant'; Exe = "$with\plant.exe"; Arguments = '--runtime 8'; SaysDone = $true }
	@{ Name = 'exceptions'; Exe = "$with\exceptions.exe"; Arguments = '--runtime 8'; SaysDone = $true }
)
$failed = 0
$ran = 0
foreach ($run in $runs) {
	$name = $run.Name
	if ($Only -and $name -notin $Only) { continue }
	$ran++
	$problems = @()
	Get-ChildItem $Out -File -Filter "$name.*" | Remove-Item # an old text must not pass for this run's
	# The viewer writes its text (what it read) at the end of the program or after this many seconds: later than the
	# programs run, so that it reads them to their end.
	$viewerProcess = Start-Process $Viewer -PassThru -WindowStyle Hidden -ArgumentList "--wait --hidden --after 10 --snapshot `"$Out\$name.png`""
	$null = $viewerProcess.Handle # for its exit code
	$waiting = $null
	for ($i = 0; $i -lt 200 -and -not [Threading.EventWaitHandle]::TryOpenExisting('Local\ThreadInsight_WaitingViewer', [ref]$waiting); $i++) { Start-Sleep -Milliseconds 100 }
	if ($waiting) { $waiting.Dispose() } else { $problems += 'the viewer did not wait for a program' }
	$start = @{ FilePath = $run.Exe; WorkingDirectory = Split-Path $run.Exe; PassThru = $true; WindowStyle = 'Hidden'
		RedirectStandardOutput = "$Out\$name.out"; RedirectStandardError = "$Out\$name.err" }
	if ($run.Arguments) { $start.ArgumentList = $run.Arguments }
	$clock = [Diagnostics.Stopwatch]::StartNew()
	$program = Start-Process @start
	$null = $program.Handle # else its exit code is not known afterwards
	if (-not $program.WaitForExit(180000)) { Stop-Process -Id $program.Id; $problems += 'still running after 180 s' }
	elseif ($program.ExitCode -ne 0) { $problems += "exit code $($program.ExitCode)" }
	$seconds = $clock.Elapsed.TotalSeconds
	if (-not $viewerProcess.WaitForExit(40000)) { Stop-Process -Id $viewerProcess.Id; $problems += 'the viewer did not end' }
	elseif ($viewerProcess.ExitCode -ne 0) { $problems += "the viewer ended with exit code $($viewerProcess.ExitCode)" }
	$report = Select-String -Path "$Out\$name.err", "$Out\$name.out" -Pattern 'AddressSanitizer' | Select-Object -First 1
	if ($report) { $problems += $report.Line.Trim() + "  ($Out\$name.err)" }
	if ($run.SaysDone -and (Get-Content "$Out\$name.out" -Tail 1) -notmatch '\bdone$') { $problems += 'did not say "done"' }
	$drain = "$Out\$name.drain.txt"
	$read = if ((Test-Path $drain) -and (Get-Content $drain -Raw -Encoding UTF8) -match ': read ([\d.,]+)') { $Matches[1] } else { '0' }
	if ($read -notmatch '[1-9]') { $problems += 'the viewer read no events of it' }
	if ($problems) { $failed++; Write-Host "FAIL  $name"; $problems | ForEach-Object { Write-Host "        $_" } }
	else { Write-Host ('PASS  {0}  ({1:0} s, {2} events read)' -f $name, $seconds, $read) }
}
if ($ran -eq 0) { Write-Host 'no such run'; exit 1 }
Write-Host "$($ran - $failed) of $ran passed; texts in $Out"
exit $failed
