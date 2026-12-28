# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# Runs the test apps with the viewer attached from their start and checks the parallel stacks page.
# For each check file check\<name>.check: the viewer waits for the next program (so its start is
# recorded), the app starts, after a while the viewer writes the page as text with the program's
# names (--stacks-text) and a picture, and the text is checked. A fix for one program must not
# break another: run all checks after each change of the viewer.
#
# A check file (one setting or check per line, # for comments):
#   app: jobqueue                   the program in the build folder (without .exe)
#   args: --clerks --runtime 60     its arguments (default: --runtime 60)
#   after: 30                       seconds until the snapshot (default 30)
#   show: flame                     the page checked: stacks (default) or flame (the flame charts' text)
#   viewer: --flame-zoom Write      more options for the viewer
#   bin: ..\..\..\build\other\Debug   the program's build folder (default: the test apps', of which one not built is a failure);
#                                   skipped if not built
#   as: Sample.OrderEngine          the program runs as a copy with this name
#   has: Clerk::run                 the text must contain this
#   not: x0  (                      the text must not contain this
#   anonhas: workspace rows: F      the text saved with Save anonymized must contain this
#   anonnot: cc_                    ... must not contain this
#   treehas: <- gui::PrimeWorker    the call trees' dump (--dump, all kinds) must contain this
#   treenot: <- gui::Ticker         ... must not contain this
#   treecount: 0 0 link A #\d+ -> B  ... between 0 and 0 of its lines match the regex
#   treefirst: ::measure  -> isRunning   in the trees each call with the first text has the second as its first call
#   count: 2 4 ^\s+box \(Worker     between 2 and 4 lines match the regex
#   wakes: 3                        rows with links from other threads, at least 3: none has more wakes than waits that
#                                   did not time out (not for waits in which APCs run: one can have several)
#   exact: callcounts.expected      every call count in the trees' dump as that file lists it (Compare-Exact)
#   exactorder: callorder.expected  the same, and the calls of each function in the file's order
#   env: THREADINSIGHT_QUEUE_EVENTS=9    an environment variable of the viewer (one a line)
# For every app also: no events lost (a check of a program made to overflow the rings says "lossy: why"), none left
# out for a thread whose kind was not known, no way that was never called ("  x0  (").
#
#   .\Run-Checks.ps1                    all checks
#   .\Run-Checks.ps1 -Only webserver,loops
param(
	[string[]]$Only,
	[string]$Viewer = (Join-Path $PSScriptRoot '..\..\..\build\Check\ThreadInsight.exe'),
	[string]$Bin = (Join-Path $PSScriptRoot '..\..\..\build\kinds\Debug'),
	[string]$Out = (Join-Path $env:TEMP 'threadinsight-checks'),
	[switch]$Hidden
)
$ErrorActionPreference = 'Stop'
$Viewer = (Resolve-Path $Viewer).Path
$Bin = (Resolve-Path $Bin).Path
New-Item -ItemType Directory -Force $Out | Out-Null
# The programs use the runtime next to them: the current one.
$runtime = Join-Path $PSScriptRoot '..\..\..\build\integration\ThreadInsightRuntime.dll'
foreach ($f in 'ThreadInsightRuntime.dll', 'ThreadInsightRuntime.pdb') {
	$from = Join-Path (Split-Path $runtime) $f
	if ((Test-Path $from) -and (-not (Test-Path "$Bin\$f") -or (Get-Item $from).LastWriteTime -gt (Get-Item "$Bin\$f").LastWriteTime)) {
		Copy-Item $from $Bin -Force
	}
}

# The call counts in the trees' dump against a file of known counts ("root > cc_a > cc_b = 1500" per node, summed over
# the kind's threads): each node of a function named cc_* (and each root main or cc_*) is listed by the cc_ functions
# on its way from its root (others, as std:: or Sleep, left out). A count that differs, a node missing and a cc_ node
# not listed are each a problem; nodes on the same way (through other functions) count together. A line "~ ..." is a
# known limit: a difference there is a note ("limit: ..."), not a problem. $ordered: also the calls of each function in
# the order of the file (those both have: a missing one is a problem of its own), each root once and in the box named after
# it, no function below an OS call (which calls none; library functions between two of the test's are left out).
function Compare-Exact([string]$treeFile, [string]$expectedFile, [bool]$ordered = $false) {
	$expected = [ordered]@{}
	$limits = @{}
	foreach ($line in Get-Content $expectedFile -Encoding UTF8) {
		if ($line -match '^\s*(#|$)') { continue }
		if ($line -notmatch '^(~\s*)?(.+?)\s*=\s*(\d+)\s*$') { return , @("bad line in $(Split-Path $expectedFile -Leaf): $line") }
		$expected[$Matches[2].Trim()] = [long]$Matches[3]
		if ($Matches[1]) { $limits[$Matches[2].Trim()] = $true }
	}
	$shown = [ordered]@{} # in the tree's order
	$rows = @{} # by the way to a function: its rows as shown, one shown twice twice (added up, it passed as in order)
	$problems = @()
	if (Test-Path $treeFile) {
		$inTrees = $false
		$stack = New-Object System.Collections.Generic.List[string]
		foreach ($line in Get-Content $treeFile -Encoding UTF8) {
			if ($line -eq 'call trees:') { $inTrees = $true; continue }
			if (-not $inTrees) { continue }
			if ($line -match '^  (\S.*?)  threads \d') { $stack.Clear(); $kind = $Matches[1]; continue } # a kind's header
			if ($line -match '^  \S') { $stack.Clear(); continue }
			# #-n: a row of calls not recorded, from the pair table (below the depth recorded).
			if ($line -notmatch '^(    +)(?:▶ )?(\S.*?)  #-?\d+ d\d+  x(\d+)') {
				# A line of the test's functions not read is a problem, not skipped.
				if ($line -match '^\s+(?:▶ )?(cc_|main\b)') { $problems += "not read: $($line.Trim())" }
				continue
			}
			$level = [int](($Matches[1].Length - 4) / 4)
			$name = $Matches[2]; $calls = [long]$Matches[3]
			while ($stack.Count -gt $level) { $stack.RemoveAt($stack.Count - 1) }
			while ($stack.Count -lt $level) { $stack.Add('') }
			$stack.Add($name)
			# Any name of the test's (cc_...): one with more after it (a module, a distinction) is not one listed, a
			# problem; it was skipped as another library's function.
			$own = '^(cc_|main$|main::cc_)'
			if ($name -notmatch $own) { continue }
			$way = @($stack | Where-Object { $_ -match $own })
			$key = $way -join ' > '
			if ($ordered) {
				if ($way.Count -eq 1 -and $kind -ne $name) { $problems += "$name is in the box of $kind" }
				if ($way.Count -eq 1 -and $shown.Contains($key)) { $problems += "$name is there twice" }
				$os = $stack | Where-Object { $_ -and $_ -notmatch $own -and $_ -notmatch '::|^lambda' }
				if ($os) { $problems += "$name is below $($os -join ', ')" }
			}
			$above = $way[0..($way.Count - 2)] -join ' > '
			if ($way.Count -gt 1) { if (-not $rows.ContainsKey($above)) { $rows[$above] = @() }; $rows[$above] += $name }
			$shown[$key] = $(if ($shown.Contains($key)) { $shown[$key] } else { 0 }) + $calls
		}
	}
	# A long way shortened: its root, how many levels, its last three.
	function Short([string]$key) {
		$parts = $key -split ' > '
		if ($parts.Count -le 5) { return $key }
		return "$($parts[0]) > ($($parts.Count - 4) more) > $(($parts | Select-Object -Last 3) -join ' > ')"
	}
	foreach ($key in $expected.Keys) {
		$limit = $(if ($limits.ContainsKey($key)) { 'limit: ' } else { '' })
		if (-not $shown.Contains($key)) { $problems += "${limit}missing: $(Short $key) (x$($expected[$key]))" }
		elseif ($shown[$key] -ne $expected[$key]) { $problems += "${limit}x$($shown[$key]), not x$($expected[$key]): $(Short $key)" }
	}
	foreach ($key in $shown.Keys | Sort-Object) {
		if ($expected.Contains($key)) { continue }
		# Below a known limit's node (deeper levels of it from the pair table): the limit's too.
		$limit = $(if (@($limits.Keys | Where-Object { $key.StartsWith($_ + ' > ') }).Count -gt 0) { 'limit: ' } else { '' })
		$problems += "${limit}not listed: $(Short $key) (x$($shown[$key]))"
	}
	if ($ordered) {
		foreach ($parent in $expected.Keys) {
			$want = @($expected.Keys | Where-Object { $_.StartsWith("$parent > ") -and $_.LastIndexOf(' > ') -eq $parent.Length -and $shown.Contains($_) } | ForEach-Object { $_.Substring($parent.Length + 3) }) -join ', '
			$got = @($rows[$parent] | Where-Object { $_ -and $expected.Contains("$parent > $_") }) -join ', '
			if ($want -ne $got) { $problems += "order in $(Short $parent): $got (not $want)" }
		}
	}
	return , $problems
}

$files = Get-ChildItem (Join-Path $PSScriptRoot '*.check') | Sort-Object Name
if ($Only) {
	$Only = $Only | ForEach-Object { $_ -split ',' } # "a,b" through powershell -File is one string
	$files = $files | Where-Object { $Only -contains $_.BaseName }
}
$failed = 0
$skipped = 0
foreach ($file in $files) {
	$name = $file.BaseName
	$app = $name; $arguments = '--runtime 60'; $after = 30; $show = 'stacks'; $viewerArgs = ''; $appBin = $Bin; $lossy = $null; $slowNames = $null
	$environment = @{}; $as = $null
	$checks = @()
	foreach ($line in Get-Content $file -Encoding UTF8) {
		if ($line -match '^\s*(#|$)') { continue }
		if ($line -match '^(\w+):\s?(.*)$') {
			switch ($Matches[1]) {
				'app' { $app = $Matches[2] }
				'args' { $arguments = $Matches[2] }
				'as' { $as = $Matches[2] }
				'after' { $after = [int]$Matches[2] }
				'show' { $show = $Matches[2] }         # the page checked: stacks (default) or flame
				'viewer' { $viewerArgs = $Matches[2] } # more options for the viewer (--flame-zoom name)
				'bin' { $appBin = Join-Path $PSScriptRoot $Matches[2] } # the program's build folder, if not the test apps'
				'slownames' { $slowNames = $Matches[2] } # "ms,count": the first names take that long (THREADINSIGHT_SLOW_NAMES)
				'env' { $variable, $setting = $Matches[2] -split '=', 2; $environment[$variable.Trim()] = $setting.Trim() }
				'lossy' { $lossy = $Matches[2] }       # events lost in the rings are expected (why): a note, not a failure
				default { $checks += , @($Matches[1], $Matches[2]) }
			}
		}
	}
	if (-not (Test-Path (Join-Path $appBin "$app.exe"))) {
		if ($appBin -eq $Bin) { $failed++; "FAIL  $name  (not built: $(Join-Path $appBin "$app.exe"))"; continue }
		# A program built elsewhere (an open-source one): skipped when not built.
		"SKIP  $name  (not built: $(Join-Path $appBin "$app.exe"))"
		$skipped++ # not counted as passed (it was: "44 of 44 passed" with programs not run)
		continue
	}
	if ($appBin -ne $Bin) {
		$appBin = (Resolve-Path $appBin).Path
		foreach ($f in 'ThreadInsightRuntime.dll', 'ThreadInsightRuntime.pdb') { Copy-Item (Join-Path (Split-Path $runtime) $f) $appBin -Force -ErrorAction SilentlyContinue }
	}
	if ($as) { Copy-Item (Join-Path $appBin "$app.exe") (Join-Path $appBin "$as.exe") -Force; $app = $as }
	$text = Join-Path $Out "$name.txt"
	$tree = Join-Path $Out "$name.tree.txt"
	$anonymized = Join-Path $Out "$name.anonymized.txt"
	if ($checks | Where-Object { $_[0] -like 'anon*' }) { $viewerArgs += " --stacks-dump `"$anonymized`"" }
	Remove-Item $text, $tree, $anonymized -ErrorAction SilentlyContinue
	$existingPids = @(Get-Process | Select-Object -ExpandProperty Id)
	$env:THREADINSIGHT_SLOW_NAMES = $slowNames # none: not set
	foreach ($variable in $environment.Keys) { [Environment]::SetEnvironmentVariable($variable, $environment[$variable]) }
	$viewerProcess = Start-Process $Viewer -ArgumentList "--wait --show $show --stacks-all-boxes $viewerArgs --after $after --snapshot `"$Out\$name.png`" --stacks-text `"$text`" --dump `"$tree`"" -PassThru -WindowStyle $(if ($Hidden) { 'Hidden' } else { 'Normal' })
	$env:THREADINSIGHT_SLOW_NAMES = $null
	foreach ($variable in $environment.Keys) { [Environment]::SetEnvironmentVariable($variable, $null) }
	# Until the viewer waits (it holds the event Local\ThreadInsight_WaitingViewer): a fixed 8 s was too
	# short on a busy PC, and the program started before it, unrecorded (or not attached at all).
	$waiting = $null
	for ($w = 0; $w -lt 300 -and -not [System.Threading.EventWaitHandle]::TryOpenExisting('Local\ThreadInsight_WaitingViewer', [ref]$waiting); $w++) {
		Start-Sleep -Milliseconds 100
	}
	if ($waiting) { $waiting.Dispose() }
	Start-Sleep -Milliseconds 500 # its list of the programs there before
	$program = Start-Process (Join-Path $appBin "$app.exe") -ArgumentList $arguments -WorkingDirectory $appBin -PassThru -WindowStyle $(if ($Hidden) { 'Hidden' } else { 'Minimized' })
	# Far too late: where its threads stand, for the search (once its window stood still for 100 s after its start, the program
	# not attached to; not seen again in 75 starts).
	if (-not $viewerProcess.WaitForExit(($after + 25) * 1000) -and (Get-Command dotnet-stack -ErrorAction SilentlyContinue)) {
		dotnet-stack report -p $viewerProcess.Id | Set-Content (Join-Path $Out "$name.stack.txt") -Encoding UTF8
	}
	$viewerProcess.WaitForExit(65000) | Out-Null
	$hung = -not $viewerProcess.HasExited
	if ($hung) { Stop-Process -Id $viewerProcess.Id }
	if (-not $program.HasExited) { Stop-Process -Id $program.Id }
	# Helper programs it started (printersim).
	Get-Process | Where-Object {
		$processPath = $_.Path
		$existingPids -notcontains $_.Id -and $processPath -and $processPath.StartsWith($appBin, [StringComparison]::OrdinalIgnoreCase)
	} | Stop-Process -ErrorAction SilentlyContinue

	$problems = @()
	$notes = @()
	if (-not (Test-Path $text)) {
		$problems += $(if ($hung) { 'no text written: the viewer did not finish (hung), stopped' } else { 'no text written: the viewer ended without it' })
	} else {
		$content = Get-Content $text -Raw -Encoding UTF8
		$lines = Get-Content $text -Encoding UTF8
		# Lost events: a failure, unless the check says the program overflows the rings on purpose ("lossy: why"):
		# then a note, the picture must be right anyway. Only a note for all, a check passed with events lost that
		# should not have been.
		if ($content -match 'events lost \(rings overflowed before they were read\): ([1-9]\d*)(?: \(in the first (\d+) s: (\d+))?') {
			$note = 'events lost: ' + $Matches[1]
			if ($Matches[2]) { $note += ', ' + $Matches[3] + ' of them in the first ' + $Matches[2] + ' s' }
			if ($lossy) { $notes += $note } else { $problems += $note }
		}
		# Events left out: their thread's kind was not known when they were processed (burst passed with 2 of them).
		if ($content -match 'events left out \(their thread''s kind not known\): ([1-9][\d.,]*)') {
			$problems += "events left out (thread kind not known): $($Matches[1])"
		}
		$phantom = @($lines | Where-Object { $_ -match '^\s+\S.*  x0  \(' })
		if ($phantom.Count -gt 0) { $problems += "ways never called: $($phantom[0].Trim())" }
		foreach ($check in $checks) {
			$kind, $value = $check
			switch ($kind) {
				'has' { if (-not $content.Contains($value)) { $problems += "missing: $value" } }
				'not' { if ($content.Contains($value)) { $problems += "present: $value" } }
				'anonhas' { if (-not ((Test-Path $anonymized) -and (Get-Content $anonymized -Raw -Encoding UTF8).Contains($value))) { $problems += "missing in the anonymized text: $value" } }
				'anonnot' { if (-not (Test-Path $anonymized) -or (Get-Content $anonymized -Raw -Encoding UTF8).Contains($value)) { $problems += "present in the anonymized text: $value" } }
				'treehas' { if (-not ((Test-Path $tree) -and (Get-Content $tree -Raw -Encoding UTF8).Contains($value))) { $problems += "missing in the trees: $value" } }
				'treenot' { if ((Test-Path $tree) -and (Get-Content $tree -Raw -Encoding UTF8).Contains($value)) { $problems += "present in the trees: $value" } }
				'treefirst' {
					$caller, $first = $value -split '\s+->\s+', 2
					$all = @(if (Test-Path $tree) { Get-Content $tree -Encoding UTF8 })
					$at = @(0..($all.Count - 1) | Where-Object { $all.Count -and $all[$_] -match '  #\d+ d\d+ ' -and $all[$_].Contains($caller) })
					if (-not $at) { $problems += "not in the trees: $caller" }
					foreach ($i in $at) { if ($i + 1 -ge $all.Count -or -not $all[$i + 1].Contains($first)) { $problems += "not the first call of ${caller}: $first" } }
				}
				'treecount' {
					if ($value -notmatch '^(\d+) (\d+) (.+)$') { $problems += "bad treecount line: $value"; break }
					$min = [int]$Matches[1]; $max = [int]$Matches[2]; $regex = $Matches[3]
					$n = if (Test-Path $tree) { @(Get-Content $tree -Encoding UTF8 | Where-Object { $_ -match $regex }).Count } else { 0 }
					if ($n -lt $min -or $n -gt $max) { $problems += "trees: count $regex = $n (expected $min..$max)" }
				}
				{ $_ -in 'exact', 'exactorder' } {
					$all = Compare-Exact $tree (Join-Path $PSScriptRoot $value) ($kind -eq 'exactorder')
					$all | Set-Content (Join-Path $Out "$name.exact.txt") -Encoding UTF8 # all of them
					$wrong = @($all | Where-Object { $_ -notlike 'limit: *' })
					$atLimits = @($all | Where-Object { $_ -like 'limit: *' }).Count
					if ($wrong.Count -gt 0) {
						$problems += "exact counts: $($wrong.Count) of the nodes wrong"
						$problems += $wrong | Select-Object -First 25
					}
					if ($atLimits -gt 0) { $notes += "exact counts: $atLimits at known limits ($name.exact.txt)" }
				}
				'wakes' {
					$rows = @($lines | Where-Object { $_ -match '^\s+row .*\[← ' })
					if ($rows.Count -lt [int]$value) { $problems += "wakes: $($rows.Count) rows have links from other threads (expected $value)" }
					foreach ($row in $rows) {
						$wakes = 0
						foreach ($m in [regex]::Matches($row, '\[← [^\]]* ×(\d+)\]')) { $wakes += [long]$m.Groups[1].Value }
						$waits = if ($row -match '\(timed out: (\d+) of (\d+)') { [long]$Matches[2] - [long]$Matches[1] } elseif ($row -match '  x(\d+)') { [long]$Matches[1] } else { 0 }
						if ($wakes -gt $waits) { $problems += "more wakes ($wakes) than waits that can have one ($waits): $($row.Trim())" }
					}
				}
				'count' {
					if ($value -notmatch '^(\d+) (\d+) (.+)$') { $problems += "bad count line: $value"; break }
					$min = [int]$Matches[1]; $max = [int]$Matches[2]; $regex = $Matches[3]
					$n = @($lines | Where-Object { $_ -match $regex }).Count
					if ($n -lt $min -or $n -gt $max) { $problems += "count $regex = $n (expected $min..$max)" }
				}
			}
		}
	}
	if ($problems.Count -eq 0) {
		"PASS  $name" + $(if ($notes.Count -gt 0) { "  (" + ($notes -join '; ') + ")" } else { '' })
	} else {
		$failed++
		"FAIL  $name"
		$problems | ForEach-Object { "        $_" }
	}
}
"{0} of {1} passed{2}; texts and pictures in {3}" -f ($files.Count - $failed - $skipped), ($files.Count - $skipped),
	$(if ($skipped -gt 0) { ", $skipped skipped (not built)" } else { '' }), $Out
exit $failed
