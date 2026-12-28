# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# What the user does in the window, step by step (the viewer's --test-steps): the workspace empty after the attach, a box from
# the thread tree, closing a box while a search is on, a double-click, a function hidden with all its copies, Reset, Auto
# attach that stays on, the ended program in the process list, the static initialization window's folds.
param(
	[string]$Viewer = (Join-Path $PSScriptRoot '..\..\..\build\Check\ThreadInsight.exe'),
	[string]$Bin = (Join-Path $PSScriptRoot '..\..\..\build\kinds\Debug'),
	[string]$Out = (Join-Path $env:TEMP 'threadinsight-workspace'),
	[string]$Only = '.'
)
$ErrorActionPreference = 'Stop' # a missing viewer or program is a failure
$Viewer = (Resolve-Path $Viewer).Path
$Bin = (Resolve-Path $Bin).Path
New-Item -ItemType Directory -Force $Out | Out-Null
$failed = 0
# The window's lines, one a step. $restart: the program is started again so many seconds after its first start.
function Get-Steps([string]$name, [string]$app, [string]$arguments, [string[]]$steps, [int]$restart = 0, [string]$more = '') {
	$log = Join-Path $Out "$name.log"
	if (Test-Path $log) { Remove-Item $log }
	$viewerProcess = Start-Process $Viewer -ArgumentList "--wait $more --after 100 --snapshot `"$Out\$name.png`" --test-steps `"$log|$($steps -join '|')`"" -PassThru -WindowStyle Hidden
	$waiting = $null # until the viewer waits: then the program
	for ($w = 0; $w -lt 300 -and -not [System.Threading.EventWaitHandle]::TryOpenExisting('Local\ThreadInsight_WaitingViewer', [ref]$waiting); $w++) { Start-Sleep -Milliseconds 100 }
	if ($waiting) { $waiting.Dispose() }
	Start-Sleep -Milliseconds 500
	$programs = @(Start-Process "$Bin\$app.exe" -ArgumentList $arguments -WorkingDirectory $Bin -PassThru -WindowStyle Hidden)
	if ($restart) {
		Start-Sleep -Seconds $restart
		$programs += Start-Process "$Bin\$app.exe" -ArgumentList $arguments -WorkingDirectory $Bin -PassThru -WindowStyle Hidden
	}
	$viewerProcess.WaitForExit(90000) | Out-Null
	foreach ($p in @($viewerProcess) + $programs) { if (-not $p.HasExited) { Stop-Process -Id $p.Id -ErrorAction SilentlyContinue } }
	@(Get-Content $log -Encoding UTF8 -ErrorAction SilentlyContinue)
}
# Each line against its pattern, in order.
function Test-Steps([string]$name, [string[]]$lines, [string[]]$is) {
	$wrong = @(for ($i = 0; $i -lt $is.Count; $i++) { if ("$($lines[$i])" -notmatch $is[$i]) { "  step $($i + 1): $($lines[$i])`n      not: $($is[$i])" } })
	if ($lines.Count -eq $is.Count -and $wrong.Count -eq 0) { "PASS  $name" } else { $script:failed++; "FAIL  $name ($($lines.Count) of $($is.Count) lines)"; $wrong }
}
$none = 'boxes: \[\];'
if ('search' -match $Only) {
	$lines = Get-Steps 'search' 'modules' '--plugin --legacy --runtime 60' 'pick Poll [legacy]', 'search tally', 'close Poll [legacy]', 'close Poll [dbclient]', 'wait', 'wait', 'next', 'search'
	Test-Steps 'no box until a thread is picked; a box closed during a search stays closed' $lines @(
		"^start => state: Running; auto: on; .*$none",
		'boxes: \[tree:[^,]*Poll \[legacy\]\];',
		'boxes: \[tree:[^,]*Poll \[legacy\]\];',
		$none, 'no box of', $none, $none,
		'boxes: \[tree:[^,]*Poll[^,]*\];',
		"search: '';")
}
if ('search2' -match $Only) {
	$lines = Get-Steps 'search2' 'modules' '--plugin --legacy --runtime 60' 'auto off', 'detach', 'search tally', 'close Poll', 'wait', 'next'
	Test-Steps 'a box the search opened, closed: neither it nor another match''s comes (no page follows: detached)' $lines @(
		'^start', '^auto', 'state: Detached;', 'boxes: \[tree:[^,]*Poll[^,]*\];', $none, $none, 'boxes: \[tree:[^,]*Poll[^,]*\];')
}
# A thread in its own box is still one of its function's threads in the thread tree: no line of its own there. The line goes to
# the shared box; clicked again, it closes both.
if ('ownbox' -match $Only) {
	$tree = '^tree .*\(Game::run x1, Player::run x2, wWinMain x1; selected: '
	$lines = Get-Steps 'ownbox' 'pong' '--runtime 60' 'pick Player::run', 'tree', 'threads Player::run;left player>Own box', 'wait', 'tree', 'pick Game::run', 'pick Player::run', 'tree', 'pick Player::run', 'tree'
	Test-Steps 'a thread in its own box has no line of its own in the thread tree' $lines @(
		"^start => .*threads: 3; .*$none", 'boxes: \[tree:pong::Player::run\];', ($tree + 'pong::Player::run\)'),
		'clicked T \d+ left player>Own box', 'threads: 3; .*boxes: \[[^,\]]*Player::run[^,\]]*, [^,\]]*Player::run[^,\]]*\];', $tree,
		'boxes: \[[^,\]]*, [^,\]]*, [^,\]]*\];', 'boxes: \[[^,\]]*, [^,\]]*, [^,\]]*\];', ($tree + 'pong::Player::run\)'),
		'boxes: \[tree:pong::Game::run\];', $tree)
}
# A search finds what can be shown: a name in hidden libraries only shows its rows for that search, one in hidden functions
# only opens no box.
if ('library' -match $Only) {
	$poller = 'boxes: \[tree:app::net::Poller::run\];'
	$both = 'boxes: \[tree:app::net::Poller::run, tree:db::Client::Impl::run\];'
	$lines = Get-Steps 'library' 'modules' '--plugin --legacy --runtime 60' 'search lock_guard', 'wait', 'search', 'double Poller::run;lock_guard', 'search Impl::run', 'search lock',
		'search lock_guard', 'library std', 'search', 'search Connection::exchange', 'hide db::Client::Impl;exchange', 'close Poller::run', 'close Impl::run', 'search Connection::exchange'
	Test-Steps 'a search for a function of a hidden library, and for a hidden function' $lines @(
		"^start .*$none",
		"\(1 of \d+ \+\d+; at tree:app::net::Poller::run: std::lock_guard::lock_guard; .* in hidden libraries only: shown for this search\.\).*$poller",
		$poller,
		$poller, 'no row of lock_guard', # the library's rows hidden again after the search
		"\(1 of 1; at tree:db::Client::Impl::run: db::Client::Impl::run; \).*$both",
		'\(1 of \d+[^;]*; at [^;]*SRWLock[^;]*; "lock": \d+ more in hidden libraries', # others match: the library stays hidden
		'\(1 of 4 .*: std::lock_guard::lock_guard; .*shown for this search\.\)',
		'\(shown\)', '^search', 'at tree:db::Client::Impl::run: db::Connection::exchange;', 'hidden: 1;', '^close', $none,
		"\(hidden; at ; .*: \d+ more in hidden functions .*$none")
}
if ('hide' -match $Only) {
	$lines = Get-Steps 'hide' 'modules' '--plugin --legacy --runtime 60' 'pick Poll [legacy]', 'pick Poll [dbclient]', 'open', 'count tally::Tally::add', 'count legacy::Tally::add', 'count note',
		'hide Poll [dbclient];tally::Tally::add', 'count tally::Tally::add', 'count legacy::Tally::add', 'hide Poll [legacy];note', 'count note', 'reset', 'wait'
	Test-Steps 'a hidden function: all its copies, no other of its name; Reset shows it again' $lines @(
		'^start', '^pick', '^pick', '^open', 'add: 3\)', 'add: 1\)', 'note: 2\)', 'hidden: 1;', 'add: 0\)', 'add: 1\)', 'hidden: 2;', 'note: 0\)', "hidden: 0; $none", 'state: Running; auto: on;')
}
# A class template: all its instances in all DLLs, no other class of its name; shown again in the Libraries pane and by Restore.
if ('hideclass' -match $Only) {
	$lines = Get-Steps 'hideclass' 'modules' '--plugin --legacy --runtime 60' 'pick Poll [legacy]', 'pick Poll [dbclient]', 'open', 'count tally::Tally::add', 'count legacy::Tally::add',
		'hideclass Poll [dbclient];tally::Tally::add', 'count tally::Tally::add', 'count legacy::Tally::add', 'showclass tally::Tally', 'count tally::Tally::add',
		'hideclass Poll [legacy];note', 'hideclass Poll [dbclient];tally::Tally::add', 'hide Poll [legacy];note', 'restore', 'count tally::Tally::add'
	Test-Steps 'a hidden class: all instances of the template, no other class of its name; shown again' $lines @(
		'^start', '^pick', '^pick', '^open', 'add: 3\)', 'add: 1\)', 'HideClass: done.*hidden: 1;', 'add: 0\)', 'add: 1\)', 'Libraries \(\d+\)\).*hidden: 0;', 'add: 3\)',
		'HideClass: grey.*hidden: 0;', 'hidden: 1;', 'hidden: 2;', 'hidden: 0;', 'add: 3\)')
}
# A class only its file knows (its methods in a header and in the .cpp), one of the same name in another file; and a search for what only a hidden class calls.
if ('hidefile' -match $Only) {
	$lines = Get-Steps 'hidefile' 'modules' '--plugin --legacy --runtime 60' 'pick Poll [legacy]', 'pick Poll [dbclient]', 'open', 'count Meter::tick', 'count Meter::rest', 'hideclass Poll [dbclient];Meter::tick', 'count Meter::tick', 'count Meter::rest',
		'showclass Meter [meter.h]', 'count Meter::tick', 'pick Poller::run', 'open', 'hideclass Poller::run;fetchRows', 'search Impl::submit'
	Test-Steps 'a hidden class of one file: not another file''s; a search says that a match is below a hidden class' $lines @(
		'^start', '^pick', '^pick', '^open', 'tick: 2\)', 'rest: 1\)', 'HideClass: done.*hidden: 1;', 'tick: 1\)', 'rest: 0\)', 'Libraries \(\d+\)\).*hidden: 0;', 'tick: 2\)', '^pick', '^open', 'hidden: 1;',
		'\(hidden; at ; .*: \d+ more in hidden functions ')
}
if ('own' -match $Only) {
	$lines = Get-Steps 'own' 'callcounts' '--runtime 60' 'pick cc_chain_thread', 'open', 'double cc_chain_thread;cc_chain_thread', 'double cc_chain_thread;Sleep', 'double cc_chain_thread;cc_side', 'double cc_chain_thread;cc_level09'
	$tree = 'boxes: \[tree:cc_chain_thread\];'
	Test-Steps 'a double-click gives a function its own box (not one without calls, nor the box''s first)' $lines @(
		'^start', $tree, $tree, $tree, $tree, $tree, 'boxes: \[own:cc_chain_thread\|[^,]*/cc_level09, tree:cc_chain_thread\];')
}
# Calls in boxes of their own, then their class or a function above them hidden: the boxes stay (they were gone until it was shown
# again), without the hidden calls in them, also with the thread's box closed and at the next updates.
if ('hideown' -match $Only) {
	$lines = Get-Steps 'hideown' 'pong' '--runtime 60' 'pick Player::run', 'open', 'double Player::run;think', 'double Player::run;aimShot', 'hideclass Player::run;shotArrival', 'wait', 'count shotArrival', 'restore', 'count shotArrival',
		'hide Player::run;think', 'wait', 'count shotArrival', 'close Player::run', 'wait'
	$own = 'own:pong::Player::run\|[^,]*think, own:pong::Player::run\|[^,]*aimShot'
	Test-Steps 'calls in boxes of their own stay when their class or a function above them is hidden' $lines @(
		'^start', '^pick', '^open', '^double', "boxes: \[$own, tree:", "HideClass: done.*boxes: \[$own, tree:", "boxes: \[$own, tree:", 'shotArrival: 0\)', "hidden: 0;", 'shotArrival: [1-9]',
		"hidden: 1;", "boxes: \[$own, tree:", 'shotArrival: [1-9]', "boxes: \[$own\];", "boxes: \[$own\];")
}
# Threads that wait in a hidden function are still in a call's own box: its header tells their deadlock, as the thread's box does.
if ('ownhere' -match $Only) {
	$lines = Get-Steps 'ownhere' 'deadlocks' '--what deep --runtime 60' 'wait', 'wait', 'wait', 'wait', 'pick Clerk::run', 'open', 'double Clerk::run;serve', 'here', 'hide Clerk::run;sign', 'wait', 'count sign', 'here'
	$here = 'here \(own:[^ ]*Clerk::serve 2 now, 2 stuck \(deadlock\), tree:[^ ]*Clerk::run 2 now, 2 stuck \(deadlock\)\)'
	Test-Steps 'threads in a hidden function: still in a call''s own box' $lines (@('^start') + @('^wait') * 4 + @('^pick', '^open', 'boxes: \[own:', $here, 'Hide: done.*hidden: 1;', '^wait', 'sign: 0\)', $here))
}
# The middle mouse button closes a box on its header only, not on a function in it.
if ('middle' -match $Only) {
	$lines = Get-Steps 'middle' 'pong' '--runtime 60' 'pick Player::run', 'open', 'threads Player::run;middlerow', 'wait', 'threads Player::run;middlebox', 'wait'
	$box = 'boxes: \[tree:pong::Player::run\];'
	Test-Steps 'the middle mouse button closes a box on its header, not on a function' $lines @(
		'^start', '^pick', $box, "middle-clicked .*, a function.*$box", $box, "middle-clicked .*Player::run\).*$none", $none)
}
# A box dragged by its header to below a lower one of its row, and back above: its own height once kept it in the row.
if ('move' -match $Only) {
	$lines = Get-Steps 'move' 'pong' '--runtime 60' 'pick Game::run', 'pick Player::run', 'search shotArrival', 'places', 'move Player::run;under Game::run', 'places', 'move Player::run;Game::run', 'places', 'move Player::run;under Game::run', 'places', 'move Game::run;after Player::run', 'places', 'move Player::run;after Game::run', 'places',
		'move Game::run;under Player::run', 'places', 'pick wWinMain', 'places' -more '--window-width 2600'
	$bar = 'slot row 1 \(new\) .*, bar at \d+,(\d+) width'
	Test-Steps 'a box moved below a lower one of its row, from both sides; no bar over a box' $lines @(
		'^start', '^pick', '^pick', '^search', '\(Game::run, Player::run; .* inside a box 0\)',
		$bar, '\(Game::run \| Player::run; .* inside a box 0\)', 'slot row 0 before', '\(Player::run, Game::run; .* inside a box 0\)',
		$bar, '\(Game::run \| Player::run; .* inside a box 0\)',
		# Beside the box of the next row: the row it leaves is gone.
		'slot row 1 before - after pong::Player::run', '\(Player::run, Game::run; ', 'slot row 0 before - after pong::Game::run', '\(Game::run, Player::run; ', $bar, '\(Player::run \| Game::run; ', '^pick', 'inside a box 0\)')
	# The bar right below the lower box (its top and height in the line), not below the moved one.
	$far = @($lines | Where-Object { $_ -match 'under pong::Game::run \(\d+,(\d+),\d+,(\d+)\).*bar at \d+,(\d+)' -and [int]$Matches[3] - [int]$Matches[1] - [int]$Matches[2] -gt 24 })
	Test-Steps 'the bar right below that box' @("$($far.Count) far") @('^0 far$')
}
if ('moves' -match $Only) {
	$lines = Get-Steps 'moves' 'modules' '--plugin --legacy --runtime 60' 'pick main', 'pick Loader::run', 'pick Poller::run', 'pick Screen::run', 'pick Impl::run', 'pick Poll [legacy]', 'search lock_guard', 'moves 600', 'places' -more '--window-width 2600'
	Test-Steps '600 boxes dropped anywhere: each where the bar was, the others where they were' $lines @(
		'^start', '^pick', '^pick', '^pick', '^pick', '^pick', '^pick', '^search', '\([1-9]\d+ moves, \d+ into a full row, 0 wrong \)', 'inside a box 0\)')
}
# A thread's function gets another name while its box is open (a second function of that name comes): the box, its opened rows,
# the calls' own boxes and the selected row stay.
if ('rename' -match $Only) {
	$lines = Get-Steps 'rename' 'threadnames' '--runtime 60 --second-after 20' 'pick cc_ThreadProc', 'open', 'select cc_ThreadProc;cc_ThreadProc', 'select cc_ThreadProc;cc_note', 'rows', 'tree', 'wait', 'wait', 'wait', 'wait', 'wait', 'wait', 'rows', 'tree'
	$rows = @($lines | Where-Object { $_ -match '^rows \((.*); selected' } | ForEach-Object { ($_ -replace '^rows \((.*?); selected.*', '$1') -replace '^.* ' })
	Test-Steps 'a thread''s function named otherwise: its box and the selected row stay' ($lines + "rows: $($rows -join ' and ')") (@(
		'^start', 'boxes: \[tree:cc_ThreadProc\];', '^open', '^select', '\(select: selected cc_note',
		'^rows \(tree:cc_ThreadProc \d+; selected tree:cc_ThreadProc cc_ThreadProc/cc_note; back , cc_ThreadProc\)', 'cc_ThreadProc x1.*selected: cc_ThreadProc\)') + @('^wait') * 6 + @(
		'^rows \(tree:cc_ThreadProc \[main.cpp\] \d+; selected tree:cc_ThreadProc \[main.cpp\] cc_ThreadProc \[main.cpp\]/cc_note; back , cc_ThreadProc \[main.cpp\]\)',
		'cc_ThreadProc \[main.cpp\] x1.*selected: cc_ThreadProc \[main.cpp\]\)', '^rows: (\d+) and \1$'))
}
# The same for a call's own box whose function is renamed: opened as before.
if ('rename2' -match $Only) {
	$lines = Get-Steps 'rename2' 'threadnames' '--runtime 60 --second-after 20' 'pick cc_ThreadProc', 'open', 'double cc_ThreadProc;stir', 'pick cc_ThreadProc', 'open', 'rows', 'wait', 'wait', 'wait', 'wait', 'wait', 'wait', 'rows'
	Test-Steps 'a function named otherwise: its own box stays as it was opened' $lines (@(
		'^start', 'boxes: \[tree:cc_ThreadProc\];', '^open', 'boxes: \[own:cc_ThreadProc\|cc_ThreadProc/stir, tree:cc_ThreadProc\];', 'boxes: \[own:cc_ThreadProc\|cc_ThreadProc/stir\];', '^open',
		'^rows \(own:cc_ThreadProc\|cc_ThreadProc/stir 2;') + @('^wait') * 6 + @(
		'^rows \(own:cc_ThreadProc \[main.cpp\]\|cc_ThreadProc \[main.cpp\]/stir \[main.cpp\] 2;'))
}
if ('init' -match $Only) {
	$lines = Get-Steps 'init' 'initexit' '--runtime 40' 'init', 'init initexit', 'init initexit'
	Test-Steps 'static initialization: the modules folded at first' $lines @(
		'^start', '^init \(> [^;]*initexit[^;]* \(5\)\)', '^init initexit \(v [^;]*initexit[^;]* \(5\);   ', '^init initexit \(> [^;]*initexit[^;]* \(5\)\)')
}
# Its filter shows the function it found, below the initializer that calls it (only the initializer was shown, folded).
# A DLL's global objects, made when the program loads it (LoadLibrary): below main; in an exe without Thread::Insight on a thread
# that calls into the DLL again and again, or never.
if ('initdll' -match $Only) {
	foreach ($case in @(('initexit', '--plugin'), ('plainhost', ''), ('plainhost', '--quiet'))) {
		$lines = Get-Steps 'initdll' $case[0] "$($case[1]) --runtime 40" 'wait', 'wait', 'init', 'init filter'
		Test-Steps "static initialization of a DLL loaded by the program: $($case -join ' ')" $lines @(
			'^start', '^wait', '^wait', '^init \((>[^;]*; )?> filter[^;]* \(1\)\)', "^init filter \(.*v filter[^;]* \(1\);   (> )?[^;]*dynamic initializer for '[^;]*g_weights'")
	}
}
if ('initfilter' -match $Only) {
	$lines = Get-Steps 'initfilter' 'staticio' '--runtime 40' 'init', 'initfilter Settings::load', 'init g_settings', 'init g_settings', 'initfilter ReadFile', 'initfilter no such function', 'initfilter'
	Test-Steps 'static initialization: the filter shows each function it finds' $lines @(
		'^start', '^init \(> [^;]*staticio[^;]* \(3\)\)',
		'before main  .  0 after main \| v [^;]*staticio[^;]* \(3\);   v [^;]*g_settings[^;]*;( +v [^;]*;)* +> Settings::load\)',
		'\(v [^;]*staticio[^;]* \(3\);   > [^;]*g_settings[^;]*\)', '\(v .*Settings::load\)',
		'before main  .  0 after main \| v .*g_settings.*ReadFile.*g_catalog.*ReadFile', '0 before main  .  0 after main \| \)',
		'^initfilter \(3 initializers  .* \| > [^;]*staticio[^;]* \(3\)\)')
}
# A link button opens the box it goes to, and that box's line in the thread tree closes it again (also the thread's own one).
# Attached again: nothing of the page before stays until the first update (its boxes and scroll bars did).
if ('attach' -match $Only) {
	$lines = Get-Steps 'attach' 'pong' '--runtime 60' 'pick Player::run', 'threads Player::run;left player>Own box', 'pick Player::run', 'pick Game::run', 'open', 'jump', 'pick Player::run', 'reattach', 'wait'
	Test-Steps 'a link button''s box closes from the thread tree; attached again: an empty page first' $lines @(
		'^start', 'boxes: \[tree:pong::Player::run\];', 'clicked T \d+ left player>Own box', $none, 'boxes: \[tree:pong::Game::run\];', 'boxes: \[tree:pong::Game::run\];',
		'jumped to pong::Player::run node \d+.*boxes: \[tree:pong::Game::run, tree:pong::Player::run, tree:pong::Player::run . T \d+\];',
		'boxes: \[tree:pong::Game::run\];', '\(at once: \[\]\)', 'state: Running;.*boxes: \[tree:pong::Game::run\];')
}
# The window's title: the program and its process id, also once detached.
if ('title' -match $Only) {
	$lines = Get-Steps 'title' 'pong' '--runtime 60' 'title', 'auto off', 'detach', 'title', 'reset', 'title', 'attach', 'title'
	Test-Steps 'the window''s title names the program and its process id' $lines @(
		'^start', '^title .*\(Thread::Insight - pong \(\d+\)\)', '^auto', 'state: Detached;', '^title .*\(Thread::Insight - pong \(\d+\), detached\)',
		'state: Not attached;', '^title .*\(Thread::Insight\)', 'state: Running;', '^title .*\(Thread::Insight - pong \(\d+\)\)')
}
if ('reset' -match $Only) {
	$lines = Get-Steps 'reset' 'modules' '--plugin --legacy --runtime 60' 'pick main', 'search main', 'filter main', 'reset', 'wait', 'auto off', 'reset', 'auto on', 'attach', 'detach'
	$running = 'process: modules \(\d+\); reset: on; '
	Test-Steps 'Reset: the window as just started, attached to again with Auto attach on' $lines @(
		'^start', 'boxes: \[tree:main\];', "search: 'main'", "filter: 'main'",
		"state: Running; auto: on; ${running}search: ''; filter: ''; .*$none",
		"state: Running; auto: on; .*threads: [1-9]\d*; .*$none",
		'state: Running; auto: off;',
		"state: Not attached; auto: off; process: modules \(\d+\); reset: off; .*threads: 0; .*$none.*\| $",
		'state: Waiting; auto: on, waiting;',
		"state: Running; auto: on; $running",
		"state: Waiting; auto: on, waiting; $running")
}
# Started again after its end, and while it still ran (the viewer stays with the one it shows until that has ended).
if ('again' -match $Only) {
	$lines = Get-Steps 'again' 'manyfiles' '--runtime 9' ('wait', 'wait', 'wait', 'wait', 'wait', 'wait', 'wait', 'wait', 'wait') -restart 16
	$states = ($lines | ForEach-Object { if ($_ -match 'state: (\w+); auto: (on|off)[^;]*; process: manyfiles \((\d+)\)( . ended)?') { "$($Matches[1]) $($Matches[2])$($Matches[4])" } else { $_ } } | Get-Unique) -join ', '
	$start = ($lines | ForEach-Object { if ($_ -match 'process: manyfiles \(\d+\)( . ended)?.*; start: (\w+);') { "$($Matches[2])$($Matches[1])" } else { $_ } } | Get-Unique) -join ', '
	Test-Steps 'Start: off while attached, on once the program has ended' @($start) @('^off, on . ended, off$')
	Test-Steps 'Auto attach stays on: the ended program in the list, then its next start' @($states) @('^Running on, Waiting on . ended, Running on$')
	$lines = Get-Steps 'overlap' 'manyfiles' '--runtime 9' ('wait', 'wait', 'wait', 'wait', 'wait', 'wait', 'wait') -restart 8
	$pids = @($lines | ForEach-Object { if ($_ -match 'state: Running.*process: manyfiles \((\d+)\)') { $Matches[1] } } | Get-Unique)
	Test-Steps 'a running program is not left for the next one' @("$($pids.Count) programs") @('^2 programs$')
}
exit $failed
