# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# The VS extension's viewer (--wait --follow) and the next program: it takes the one announced (the event
# ThreadInsight_Viewer_<pid>_Next, as the extension sets it), also another program than the one it shows, whether that one
# has ended or still runs; it leaves one alone that was not announced.
param(
	[string]$Viewer = (Join-Path $PSScriptRoot '..\..\..\build\Check\ThreadInsight.exe'),
	[string]$Bin = (Join-Path $PSScriptRoot '..\..\..\build\kinds\Debug')
)
$ErrorActionPreference = 'Stop' # a missing viewer or program is a failure
$Viewer = (Resolve-Path $Viewer).Path
$Bin = (Resolve-Path $Bin).Path
$failed = 0
function Start-App([string]$name) { Start-Process "$Bin\$name.exe" -ArgumentList '--runtime 40' -PassThru -WindowStyle Hidden }
foreach ($case in @(
		@{ Name = 'another program, after the first one ended'; End = $true; Tell = $true },
		@{ Name = 'another program, while the first one runs'; End = $false; Tell = $true },
		@{ Name = 'another program, not announced'; End = $true; Tell = $false })) {
	$viewerProcess = Start-Process $Viewer -ArgumentList '--wait --follow' -PassThru
	$event = $null
	for ($i = 0; $i -lt 150 -and -not [System.Threading.EventWaitHandle]::TryOpenExisting('Local\ThreadInsight_WaitingViewer', [ref]$event); $i++) { Start-Sleep -Milliseconds 100 }
	if ($event) { $event.Dispose() }
	$first = Start-App 'event_loop'
	Start-Sleep 5
	if ($case.End) { Stop-Process -Id $first.Id -ErrorAction SilentlyContinue; Start-Sleep 1 }
	$problem = $null
	if ($case.Tell) {
		$next = $null
		if ([System.Threading.EventWaitHandle]::TryOpenExisting("Local\ThreadInsight_Viewer_$($viewerProcess.Id)_Next", [ref]$next)) {
			[void]$next.Set()
			for ($i = 0; $i -lt 750 -and $next.WaitOne(0); $i++) { Start-Sleep -Milliseconds 20 }
			if ($next.WaitOne(0)) { $problem = 'the viewer did not answer in 15 s' }
			$next.Dispose()
		} else { $problem = 'the viewer has no event for the next program' }
	}
	$second = Start-App 'pingpong'
	Start-Sleep 5
	$viewerProcess.Refresh()
	$title = $viewerProcess.MainWindowTitle
	$shown = $(if ($case.Tell) { "pingpong ($($second.Id))" } else { "event_loop ($($first.Id)), ended, exit code " })
	if (-not $problem -and -not $title.StartsWith("Thread::Insight - $shown")) { $problem = "shows '$title', not $shown" }
	foreach ($p in $viewerProcess, $first, $second) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -ErrorAction SilentlyContinue } }
	if ($problem) { $failed++; "FAIL  $($case.Name): $problem" } else { "PASS  $($case.Name)" }
	Start-Sleep 1
}
exit $failed
