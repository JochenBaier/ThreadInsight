# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# The I/O panel's tree: a file with its whole path (longer than the 110 characters the runtime kept once) in its folder, the
# function that writes it, its calls; thousands of files with no call lost.
param(
	[string]$Viewer = (Join-Path $PSScriptRoot '..\..\..\build\Check\ThreadInsight.exe'),
	[string]$Bin = (Join-Path $PSScriptRoot '..\..\..\build\kinds\Debug'),
	[string]$Out = (Join-Path $env:TEMP 'threadinsight-iotree')
)
$ErrorActionPreference = 'Stop' # a missing viewer or program is a failure
$Viewer = (Resolve-Path $Viewer).Path
$Bin = (Resolve-Path $Bin).Path
$deep = Join-Path $Out 'a folder with a long name, as build systems make them\and another one in it that has its share of the path\work'
New-Item -ItemType Directory -Force $deep | Out-Null
$log = Join-Path $env:TEMP 'threadinsight-testendpoint.log'
$failed = 0
# The panel's lines, each with two spaces a level: "  data_1.csv [r 0 w 12]".
function Get-Tree([string]$app, [string]$test, [int]$after) {
	$before = if (Test-Path $log) { @(Get-Content $log).Count } else { 0 }
	$viewerProcess = Start-Process $Viewer -ArgumentList "--wait --after $after --snapshot `"$Out\$app.png`" --test-endpoint `"$test`"" -PassThru -WindowStyle Hidden
	$waiting = $null # until the viewer waits: then the program
	for ($w = 0; $w -lt 300 -and -not [System.Threading.EventWaitHandle]::TryOpenExisting('Local\ThreadInsight_WaitingViewer', [ref]$waiting); $w++) { Start-Sleep -Milliseconds 100 }
	if ($waiting) { $waiting.Dispose() }
	Start-Sleep -Milliseconds 500
	$program = Start-Process "$Bin\$app.exe" -ArgumentList '--runtime 20' -WorkingDirectory $deep -PassThru -WindowStyle Hidden
	$viewerProcess.WaitForExit(60000) | Out-Null
	foreach ($p in $viewerProcess, $program) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -ErrorAction SilentlyContinue } }
	$line = @(Get-Content $log -Encoding UTF8 -ErrorAction SilentlyContinue | Select-Object -Skip $before) -join '; '
	$line -replace '^.*?(: shown|: [^;]*); ', '' -split '; '
}
function Test-That([string]$name, [bool]$ok, $lines) {
	if ($ok) { "PASS  $name" } else { $script:failed++; "FAIL  ${name}:"; $lines | Select-Object -First 30 }
}
$tree = @(Get-Tree 'file_writer' 'Writer::run;data_;8' 11)
$folder = @($tree -match ('^' + [regex]::Escape((Get-Item $deep).FullName) + '\\data \[r 0 w (\d+)\]$'))
Test-That 'the folder with its whole path' ($deep.Length -gt 130 -and $folder.Count -eq 1) $tree
Test-That 'a file in it, the function that writes it under it' (($tree -join "`n") -match '\n  data_\d\.csv \[r 0 w (\d+)\]\n    \S.* \[r 0 w \d+\]') $tree
$files = @($tree | ForEach-Object { if ($_ -match '^  data_\d\.csv \[r 0 w (\d+)\]$') { [long]$Matches[1] } })
Test-That 'the folder''s calls are its files'' calls' ($folder.Count -eq 1 -and $folder[0] -match 'w (\d+)\]' -and [long]$Matches[1] -gt 0 -and [long]$Matches[1] -eq ($files | Measure-Object -Sum).Sum) $tree
# Clicks fold and open, Left goes to what a line is in, the filter shows a file's folder and functions.
$steps = (Get-Tree 'file_writer' 'StatsReporter::run;stats;8;click stats.log,click stats.log,click StatsReporter::report,Left,Left,Left,Left,Right,filter STATS.log,filter nothing like it,filter,fresh' 11) -join '; '
$steps = @($steps -split ' \|\| ')
$is = @(
	'  stats\.log \[r 0 w \d+\]; console.* \| stats\.log \| .*stats\.log: 0 reads, \d+ writes?$',
	'stats\.log \[r 0 w \d+\];     StatsReporter::report \(.*WriteFile',
	'\| StatsReporter::report \| ',
	'\| stats\.log \| ',
	'\| stats\.log \| ',
	'work \| ',
	'^Left => [^;]*work \[r 0 w \d+\]; console',
	'^Right => [^;]*work \[r 0 w \d+\];   stats',
	'^filter STATS\.log => [^;]*work \[[^;]*;   stats\.log \[[^;]*;     StatsReporter::report [^;]*$',
	'=> No matching results',
	'console',
	'^fresh => (?!.*(stats\.log|StatsReporter)).*work \[r 0 w \d+\]') # all folded when it opens
$wrong = @(for ($i = 0; $i -lt $is.Count; $i++) { if ($steps[$i] -notmatch $is[$i]) { "step $($i + 1): $($steps[$i])" } })
Test-That 'clicks, keys and the filter' ($steps.Count -eq $is.Count -and $wrong.Count -eq 0) $wrong
$tree = @(Get-Tree 'manyfiles' 'main;manyfiles;8' 11)
$writes = ($tree -match '^\S' | ForEach-Object { if ($_ -match 'w (\d+)\]$') { [long]$Matches[1] } } | Measure-Object -Sum).Sum
# 100 files written 300 times, then those and 2,900 others 10 times each.
$each = "$(@($tree -match '^  page\d+\.manyfiles \[r 0 w 310\]$').Count) $(@($tree -match '^  page\d+\.manyfiles \[r 0 w 10\]$').Count)"
Test-That "3,000 files: 100 with 310 writes, 2,900 with 10" ($each -eq '100 2900') $each
Test-That "3,000 files: all 60,000 writes there (and a few of the console's)" ($writes -ge 60000 -and $writes -lt 60100) ($tree -match '^\S')
exit $failed
