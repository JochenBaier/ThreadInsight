# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# The viewer attached to a program already running, whose main thread waits: it made no call since, and is known only as the
# thread that started the others ("T 1234"). Once it makes one, it is main, once in the list of threads. "T 1234" must not
# stay there too, as ended.
# And a program whose threads start others and end: those are no silent threads ("T 1234", no call seen), attached to from the
# start or after their end.
param(
	[string]$Viewer = (Join-Path $PSScriptRoot '..\..\..\build\Check\ThreadInsight.exe'),
	[string]$Bin = (Join-Path $PSScriptRoot '..\..\..\build\kinds\Debug'),
	[string]$Out = (Join-Path $env:TEMP 'threadinsight-late')
)
$ErrorActionPreference = 'Stop' # a missing viewer or program is a failure
$Viewer = (Resolve-Path $Viewer).Path
$Bin = (Resolve-Path $Bin).Path
New-Item -ItemType Directory -Force $Out | Out-Null
Remove-Item "$Out\late_*.kinds.txt" -ErrorAction SilentlyContinue
# pingpong's main thread sleeps from its start to its end, then asks for the number of rounds.
$program = Start-Process "$Bin\pingpong.exe" -ArgumentList '--runtime 9' -PassThru -WindowStyle Hidden
Start-Sleep 1
$viewerProcess = Start-Process $Viewer -ArgumentList "--pid $($program.Id) --after 4;13 --snapshot `"$Out\late.png`"" -PassThru -WindowStyle Hidden
$viewerProcess.WaitForExit(60000) | Out-Null
foreach ($p in $viewerProcess, $program) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -ErrorAction SilentlyContinue } }
$program = Start-Process "$Bin\starters.exe" -ArgumentList '--runtime 14' -PassThru -WindowStyle Hidden
Start-Sleep 1
$early = Start-Process $Viewer -ArgumentList "--pid $($program.Id) --after 3;9 --snapshot `"$Out\late_early.png`"" -PassThru -WindowStyle Hidden
$early.WaitForExit(30000) | Out-Null
$after = Start-Process $Viewer -ArgumentList "--pid $($program.Id) --after 2;3 --snapshot `"$Out\late_after.png`"" -PassThru -WindowStyle Hidden
$after.WaitForExit(30000) | Out-Null
foreach ($p in $early, $after, $program) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -ErrorAction SilentlyContinue } }
# Short threads that start others: none of them is a silent one, not even for a moment.
$program = Start-Process "$Bin\starters.exe" -ArgumentList '--short --runtime 20' -PassThru -WindowStyle Hidden
Start-Sleep 1
$log = "$Out\late_short.log"
if (Test-Path $log) { Remove-Item $log }
$short = Start-Process $Viewer -ArgumentList "--pid $($program.Id) --test-steps `"$log|$(@('tree') * 7 -join '|')`"" -PassThru
$short.WaitForExit(30000) | Out-Null
foreach ($p in $short, $program) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -ErrorAction SilentlyContinue } }
$failed = 0
$trees = @(Get-Content $log -ErrorAction SilentlyContinue | Where-Object { $_ -match '^tree ' })
$silent = @($trees | Where-Object { $_ -match '^tree \((.*, )?T \d+ ' -or $_ -notmatch 'request x' })
if ($trees.Count -eq 7 -and $silent.Count -eq 0) { 'PASS  short threads that start others: not listed as silent' }
else { $failed++; "FAIL  short threads that start others: $($silent.Count) of $($trees.Count) looks: $($silent | Select-Object -First 1)" }
foreach ($case in @(
		@{ File = 'late_1'; Name = 'while main waits: "T <id>", waiting'; Has = '^T \d+\tthreads 1\twaiting'; Not = '^main\t' },
		@{ File = 'late_2'; Name = 'after its first call: main only'; Has = '^main\t'; Not = '^T \d+\t' },
		@{ File = 'late_early_2'; Name = 'threads that started others and ended while attached: not listed as silent'; Has = 'Station::run\tthreads 3\t.*\tstarter (parts::)?Setup::run'; Not = '^T \d+\t' },
		@{ File = 'late_after_2'; Name = 'threads that started others and ended before the attach: not listed either'; Has = 'Station::run\tthreads 3\t.*\tstarter -'; Not = '^T \d+\t' })) {
	$lines = @(Get-Content "$Out\$($case.File).kinds.txt" -ErrorAction SilentlyContinue)
	if (($lines -match $case.Has).Count -eq 1 -and ($lines -match $case.Not).Count -eq 0) { "PASS  $($case.Name)" }
	else { $failed++; "FAIL  $($case.Name): $($lines -join ' | ')" }
}
exit $failed
