# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# File > Start program, one viewer from start to end: a file that is not there, a program without hooks that ends, one that
# runs on, one without hooks whose DLL has them (the runtime is not beside it: found in its PATH), and one started by
# another program while the one before still runs; it ends after a detach. The viewer lies as in the extension: viewer\ and runtime\ side by side.
param(
	[string]$Viewer = (Join-Path $PSScriptRoot '..\..\..\build\Check\ThreadInsight.exe'),
	[string]$Bin = (Join-Path $PSScriptRoot '..\..\..\build\kinds\Debug')
)
$ErrorActionPreference = 'Stop' # a missing viewer or program is a failure
$root = (Resolve-Path "$PSScriptRoot\..\..\..").Path
$out = "$root\build\check-start"
New-Item -ItemType Directory -Force "$out\viewer", "$out\runtime", "$out\app\plugins" | Out-Null
Copy-Item "$(Split-Path (Resolve-Path $Viewer))\*" "$out\viewer" -Recurse -Force
Copy-Item "$root\build\integration\ThreadInsightRuntime.dll" "$out\runtime" -Force
Copy-Item "$Bin\plainhost.exe" "$out\app" -Force
Copy-Item "$Bin\plugins\filter.*" "$out\app\plugins" -Force
if (Get-ChildItem "$out\app" -Recurse -Filter ThreadInsightRuntime.dll) { throw 'the runtime is beside the program: nothing to test' }
# Without hooks, the runtime beside them (as after the hooks were switched off): one runs already, one is started.
New-Item -ItemType Directory -Force "$out\beside" | Out-Null
Copy-Item "$root\build\integration\ThreadInsightRuntime.dll" "$out\beside" -Force
foreach ($name in 'idle', 'late') { Copy-Item "$env:SystemRoot\System32\PING.EXE" "$out\beside\$name.exe" -Force }
$log = "$out\steps.log"
if (Test-Path $log) { Remove-Item $log }
$cmd = "$env:SystemRoot\System32\cmd.exe"
$hosted = "$out\app\plainhost.exe"
$steps = @(
	"start $out\app\missing.exe",
	"start $cmd;/c exit 5", 'wait 1', 'wait 2', 'wait 3',
	"start $out\beside\late.exe;-n 9 127.0.0.1", 'wait 4', 'wait 5', 'wait 6', 'wait 7',
	"start $hosted;--runtime 20", 'wait 8', 'wait 9', 'wait 10',
	"start $cmd;/c `"$hosted`" --runtime 9", 'wait 11', 'wait 12', 'wait 13',
	'detach', 'wait 14', 'wait 15', 'wait 16')
# The same end while the next program is waited for: the status bar goes on saying so.
$waitLog = "$out\steps-wait.log"
if (Test-Path $waitLog) { Remove-Item $waitLog }
$waitSteps = @("start $hosted;--runtime 7", 'wait 1', 'detach', 'auto on', 'wait 2', 'wait 3', 'wait 4', 'wait 5', 'wait 6', 'refresh')
$idle = Start-Process "$out\beside\idle.exe" -ArgumentList '-n 90 127.0.0.1' -PassThru -WindowStyle Hidden
$process = Start-Process "$out\viewer\ThreadInsight.exe" -ArgumentList "--test-steps `"$log|$(($steps -join '|').Replace('"', '\"'))`"" -PassThru
$ended = $process.WaitForExit(90000)
if (-not $idle.HasExited) { Stop-Process -Id $idle.Id } # else it is in the list, and there is a program to choose
if ($ended) {
	$process = Start-Process "$out\viewer\ThreadInsight.exe" -ArgumentList "--test-steps `"$waitLog|$(($waitSteps -join '|').Replace('"', '\"'))`"" -PassThru
	$ended = $process.WaitForExit(40000)
}
if (-not $ended) { Stop-Process -Id $process.Id; 'FAIL  the viewer did not end' ; exit 1 }
$lines = @(Get-Content $log)
$failed = 0
function Expect([string]$what, [string]$step, [string[]]$patterns) {
	$line = "$($lines | Where-Object { $_.StartsWith($step) } | Select-Object -First 1)"
	$missing = @($patterns | Where-Object { $line -notmatch $_ })
	if ($missing) { $script:failed++; "FAIL  $what"; "      not there: $($missing -join ' ; ')"; "      $line" } else { "PASS  $what" }
}
Expect 'a program that runs without hooks, the runtime beside it' 'start =>' 'process: idle \(\d+\): ThreadInsightRuntime\.dll is next to it, but it did not load it'
Expect 'Start: on with nothing attached' 'start =>' 'start: on;'
Expect 'a file that is not there' "start $out\app\missing" 'state: Not attached;', 'missing\.exe could not be started'
Expect 'a program without hooks that ends' 'wait 3' 'state: Not attached;', 'cmd\.exe ended \(exit code 5\) and ran no code with Thread::Insight', 'process: (?!cmd)'
Expect 'a program without hooks, just started' 'wait 4' 'state: Waiting;', 'process: late \(\d+\) .+ no calls yet;', 'start: on;'
Expect 'a program without hooks that runs on' 'wait 7' 'state: Waiting;', 'process: late \(\d+\): late\.exe runs, but', 'late\.exe runs, but no code with Thread::Insight has run in it so far'
Expect 'a DLL with hooks, the runtime in the PATH; Start off while attached' 'wait 10' 'state: Running;', 'process: plainhost \(\d+\);', 'threads: [1-9]', 'start: off;'
Expect 'a program another one starts' 'wait 13' 'state: Running;', 'process: plainhost \(\d+\);', 'threads: [1-9]'
$pids = @($lines | Where-Object { $_ -match '^wait 1[03]\b' } | ForEach-Object { if ($_ -match 'process: plainhost \((\d+)\)') { $Matches[1] } })
if ($pids.Count -ne 2 -or $pids[0] -eq $pids[1]) { $failed++; "FAIL  the second one is not shown: $($pids -join ', ')" }
Expect 'detached, it still runs; Start on again' 'detach' 'state: Detached;', "process: plainhost \($($pids[-1])\);", 'start: on;'
Expect 'it ended after the detach: not to be attached to any more' 'wait 16' "process: (?!plainhost \($($pids[-1])\))"
$waited = @(Get-Content $waitLog)
$own = "$($waited | Where-Object { $_ -like 'detach*' })" -replace '^.*process: plainhost \((\d+)\).*$', '$1'
$lines = $waited
Expect 'detached, the next program waited for' 'auto on' 'state: Waiting;', "process: plainhost \($own\);", 'status: Waiting for a new process'
Expect 'it ended meanwhile: still said to be waiting' 'wait 6' 'state: Waiting;', "process: (?!plainhost \($own\))", 'status: Waiting for a new process'
Expect 'Refresh, no program there: why, also while one is waited for' 'refresh' 'state: Waiting;', 'status: No program with Thread::Insight found'
exit $failed
