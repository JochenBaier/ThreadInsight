# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# Every test suite there is, one after the other, before a release: builds the runtime, the check viewer and the test
# programs, then runs each suite and lists the results at the end. About an hour; start no hooked program and no other
# viewer meanwhile (the checks' viewers wait for the next one, whichever it is), and close the viewers of the last run.
#
#   .\Run-AllTests.ps1
#   .\Run-AllTests.ps1 -List                    the suites' names
#   .\Run-AllTests.ps1 -Only core,start,asan    some of them
#   .\Run-AllTests.ps1 -NoBuild                 with what is built
#
# Each suite's output goes to <Out>\<name>.log; its last lines are shown when it fails. Exit code: how many failed.
param(
	[string[]]$Only,
	[switch]$List,
	[switch]$NoBuild,
	[string]$Out = "$env:TEMP\threadinsight-tests"
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..").Path
$check = "$PSScriptRoot\kinds\check"
$suites = @(
	@{ Name = 'core'; What = 'the viewer''s logic, no program needed'; Project = "$PSScriptRoot\core-checks\CoreChecks.csproj" }
	@{ Name = 'start'; What = 'start, attach, waits, handles, failed allocations'; Project = "$PSScriptRoot\start-checks\StartChecks.csproj" }
	@{ Name = 'pages'; What = 'the pages of all example programs (check\*.check)'; Script = "$check\Run-Checks.ps1"; Arguments = '-Hidden' }
	@{ Name = 'workspace'; What = 'what the user does in the window'; Script = "$check\Check-Workspace.ps1" }
	@{ Name = 'threadclick'; What = 'clicks in the thread tree'; Script = "$check\Check-ThreadClick.ps1" }
	@{ Name = 'iotree'; What = 'the I/O tree'; Script = "$check\Check-IoTree.ps1" }
	@{ Name = 'lateattach'; What = 'attaching to a running program'; Script = "$check\Check-LateAttach.ps1" }
	@{ Name = 'follow'; What = 'the page follows the program'; Script = "$check\Check-Follow.ps1" }
	@{ Name = 'startprogram'; What = 'programs started from the viewer'; Script = "$check\Check-StartProgram.ps1" }
	@{ Name = 'filesfree'; What = 'the program''s files can be built again after its end'; Script = "$check\Check-FilesFree.ps1" }
	@{ Name = 'source'; What = 'Go to source'; Script = "$check\Check-Source.ps1" }
	@{ Name = 'postbuild'; What = 'the build integration: post-build steps'; Script = "$PSScriptRoot\postbuild\Check-PostBuild.ps1" }
	@{ Name = 'sharedlib'; What = 'the build integration: a library shared by projects'; Script = "$PSScriptRoot\sharedlib\Check-SharedLib.ps1" }
	@{ Name = 'asan'; What = 'AddressSanitizer: hooked programs, the runtime'; Script = "$PSScriptRoot\asan\Check-Asan.ps1" }
)
if ($List) { $suites | ForEach-Object { '{0,-12} {1}' -f $_.Name, $_.What }; exit 0 }
$unknown = @($Only | Where-Object { $_ -and $_ -notin $suites.Name })
if ($unknown) { Write-Host "no such suite: $($unknown -join ', ') (-List shows them)"; exit 1 }
New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path

# Runs a command line with its output in a log. Its exit code. A window of its own, hidden: Run-Checks' and the
# programs' output does not mix with this one's.
function Invoke-Logged([string]$name, [string]$command) {
	$log = "$Out\$name.log"
	$process = Start-Process $env:ComSpec -ArgumentList "/d /s /c `"$command > `"$log`" 2>&1`"" -WorkingDirectory $root -WindowStyle Hidden -PassThru
	$null = $process.Handle # else its exit code is not known afterwards
	$process.WaitForExit()
	$process.ExitCode
}
function Show-End([string]$name) { Get-Content "$Out\$name.log" -Tail 15 | ForEach-Object { Write-Host "        $_" } }
# A build's error lines (they can be far above its end); none: its end.
function Show-Errors([string]$name) {
	$errors = @(Get-Content "$Out\$name.log" | Where-Object { $_ -match '\berror\b' } | Select-Object -Unique -First 15)
	if ($errors) { $errors | ForEach-Object { Write-Host "        $($_.Trim())" } } else { Show-End $name }
}

$results = @()
$all = [Diagnostics.Stopwatch]::StartNew()
if (-not $NoBuild) {
	$builds = @(
		@('build-runtime', "`"$root\src\ThreadInsight.Runtime\build.cmd`""),
		@('build-viewer', 'dotnet build src\ThreadInsight.App -c Release -o build\Check'),
		@('build-programs', 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\kinds\Build-Programs.ps1')
	)
	foreach ($build in $builds) {
		$code = Invoke-Logged $build[0] $build[1]
		if ($code -ne 0) { Write-Host "FAIL  $($build[0])  (a file that cannot be opened: a program of an earlier run still runs)"; Show-Errors $build[0]; exit 1 } # nothing to test
		Write-Host "      $($build[0]) done"
	}
}
foreach ($suite in $suites) {
	if ($Only -and $suite.Name -notin $Only) { continue }
	$clock = [Diagnostics.Stopwatch]::StartNew()
	$command = if ($suite.Project) { "dotnet run --project `"$($suite.Project)`" -c Release" }
		else { "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$($suite.Script)`" $($suite.Arguments)" }
	$code = Invoke-Logged $suite.Name $command
	$line = '{0}  {1,-12} {2,4:0} s  {3}' -f $(if ($code -eq 0) { 'PASS' } else { 'FAIL' }), $suite.Name, $clock.Elapsed.TotalSeconds, $suite.What
	$results += [pscustomobject]@{ Failed = $code -ne 0; Line = $line }
	Write-Host $line
	if ($code -ne 0) { Show-End $suite.Name }
}
$failed = @($results | Where-Object Failed).Count
if ($failed) { Write-Host ''; $results | Where-Object Failed | ForEach-Object { Write-Host $_.Line } }
Write-Host ('{0} of {1} suites passed in {2:0} minutes; logs in {3}' -f ($results.Count - $failed), $results.Count, $all.Elapsed.TotalMinutes, $Out)
exit $failed
