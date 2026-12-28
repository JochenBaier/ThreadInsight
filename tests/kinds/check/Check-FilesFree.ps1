# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# The program has ended and its page is still open: its .pdb, .exe and .dll can be written again (the next build). The page
# stays complete: its names, and a call opened only after the end.
param(
	[string]$Viewer = (Join-Path $PSScriptRoot '..\..\..\build\Check\ThreadInsight.exe'),
	[string]$Bin = (Join-Path $PSScriptRoot '..\..\..\build\kinds\Debug'),
	[string]$Out = (Join-Path $env:TEMP 'threadinsight-free')
)
$ErrorActionPreference = 'Stop' # a missing viewer or program is a failure
$Viewer = (Resolve-Path $Viewer).Path
$Bin = (Resolve-Path $Bin).Path
New-Item -ItemType Directory -Force $Out | Out-Null
Remove-Item "$Out\free*" -ErrorAction SilentlyContinue
$files = 'modules.exe', 'modules.pdb', 'dbclient.dll', 'dbclient.pdb', 'ThreadInsightRuntime.dll', 'ThreadInsightRuntime.pdb' | ForEach-Object { Join-Path $Bin $_ }
function Get-Locked {
	foreach ($f in $files) {
		try { [IO.File]::Open($f, 'Open', 'ReadWrite', 'None').Close() } catch { Split-Path $f -Leaf }
	}
}
$program = Start-Process "$Bin\modules.exe" -ArgumentList '--runtime 5' -PassThru -WindowStyle Hidden
Start-Sleep 1
$viewerProcess = Start-Process $Viewer -ArgumentList "--pid $($program.Id) --after 16 --snapshot `"$Out\free.png`" --stacks-text `"$Out\free.txt`"" -PassThru -WindowStyle Hidden
$failed = 0
if (-not $program.WaitForExit(30000)) { Stop-Process -Id $program.Id -ErrorAction SilentlyContinue; $failed++; 'FAIL  the program did not end' }
# As soon as the last calls are analysed.
$since = [Diagnostics.Stopwatch]::StartNew()
do { Start-Sleep -Milliseconds 100; $locked = @(Get-Locked) } while ($locked.Count -gt 0 -and $since.Elapsed.TotalSeconds -lt 8)
$ms = [int]$since.Elapsed.TotalMilliseconds
if ($viewerProcess.HasExited) { $failed++; 'FAIL  the viewer has ended already' }
elseif ($locked.Count -eq 0) { "PASS  the files are free $ms ms after the end" }
else { $failed++; "FAIL  still open $ms ms after the end: $($locked -join ', ')" }
$viewerProcess.WaitForExit(60000) | Out-Null
# Files nobody opened are free too: the viewer must have shown the program.
if (-not (Select-String -Path "$Out\free.txt" -Pattern '^\s*box \(' -Quiet -ErrorAction SilentlyContinue)) { $failed++; 'FAIL  the viewer has not shown the program' }
if (-not $viewerProcess.HasExited) { Stop-Process -Id $viewerProcess.Id -ErrorAction SilentlyContinue }
exit $failed
