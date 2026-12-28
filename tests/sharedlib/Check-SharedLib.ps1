# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# A static library with hooks, used by five programs: one with hooks, one with the runtime only, one with hooks whose DLLs are
# looked for in System32 only (/DEPENDENTLOADFLAG), one with hooks written to another folder than $(OutDir),
# and one that knows nothing of ThreadInsight (a tool of the same solution, or of another one). All link and run; the last without the runtime.
$ErrorActionPreference = 'Stop' # a missing viewer or program is a failure
$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -version '[17,18)' -find 'MSBuild\Current\Bin\MSBuild.exe' | Select-Object -First 1
Add-Type -Namespace Win32 -Name ErrorMode -MemberDefinition '[DllImport("kernel32.dll")] public static extern uint SetErrorMode(uint mode);'
[void][Win32.ErrorMode]::SetErrorMode(1) # a DLL not found: an exit code, no message box that waits
$failed = 0
foreach ($case in @(@{ Name = 'hooked'; Runtime = $true }, @{ Name = 'linkonly'; Runtime = $true }, @{ Name = 'system32'; Runtime = $true }, @{ Name = 'elsewhere'; Runtime = $true; Folder = 'bin\' }, @{ Name = 'plain'; Runtime = $false })) {
	$exe = Join-Path $PSScriptRoot "..\..\build\sharedlib\$($case.Name)\$($case.Folder)$($case.Name).exe"
	$runtime = Join-Path (Split-Path $exe) 'ThreadInsightRuntime.dll'
	if (Test-Path $runtime) { Remove-Item $runtime } # of the last run
	$out = & $msbuild "$PSScriptRoot\$($case.Name).vcxproj" -t:Rebuild -p:Configuration=Debug -p:Platform=x64 -nologo -v:m
	$problem = if ($LASTEXITCODE -ne 0) { ($out | Select-String 'error' | Select-Object -First 3) -join "`n" }
	else {
		$uses = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($exe)).Contains('ThreadInsightRuntime.dll')
		& $exe
		if ($LASTEXITCODE -ne 0) { "ended with $LASTEXITCODE" } elseif ($uses -ne $case.Runtime) { "uses the runtime: $uses" }
	}
	if ($problem) { $failed++ }
	"$(if ($problem) { "FAILED $($case.Name): $problem" } else { "ok     $($case.Name)" })"
}
# The runtime in a folder with an apostrophe (the extension puts it into the user's: C:\Users\O'Brien): for a program with hooks, and
# for the static library alone. Microsoft's rules stop at a single apostrophe in a library's path (MSB4100; two of them pass).
$folder = Join-Path $PSScriptRoot "..\..\build\sharedlib\O'Brien files"
New-Item -ItemType Directory -Force $folder | Out-Null
$folder = (Resolve-Path $folder).Path
Copy-Item "$PSScriptRoot\..\..\build\integration\*" $folder
foreach ($name in 'hooked', 'plain') {
	$out = & $msbuild "$PSScriptRoot\$name.vcxproj" -t:Rebuild -p:Configuration=Debug -p:Platform=x64 "-p:ForceImportAfterCppTargets=$folder\ThreadInsight.targets" -nologo -v:m
	$problem = if ($LASTEXITCODE -ne 0) { ($out | Select-String 'error' | Select-Object -First 3) -join "`n" }
	elseif (-not ($out | Select-String -SimpleMatch "runtime from $folder\")) { 'not built with the runtime in that folder' }
	else {
		& "$PSScriptRoot\..\..\build\sharedlib\$name\$name.exe"
		if ($LASTEXITCODE -ne 0) { "ended with $LASTEXITCODE" }
	}
	if ($problem) { $failed++ }
	"$(if ($problem) { "FAILED $name, folder with an apostrophe: $problem" } else { "ok     $name, folder with an apostrophe" })"
}
# A program with an import of its own where ThreadInsight.targets goes (ForceImportAfterCppTargets), switched on and off with
# Set-ThreadInsight.ps1: its import counts in both cases (ownimport.cpp does not compile without it).
$folder = Join-Path $PSScriptRoot '..\..\build\sharedlib\ownimport'
New-Item -ItemType Directory -Force $folder | Out-Null
Copy-Item "$PSScriptRoot\ownimport.*" $folder
foreach ($on in $true, $false) {
	& "$PSScriptRoot\..\..\build\integration\Set-ThreadInsight.ps1" -Project "$folder\ownimport.vcxproj" -Enabled $on | Out-Null
	$out = & $msbuild "$folder\ownimport.vcxproj" -t:Rebuild -p:Configuration=Debug -p:Platform=x64 -nologo -v:m
	$problem = if ($LASTEXITCODE -ne 0) { ($out | Select-String 'error' | Select-Object -First 3) -join "`n" }
	else {
		$uses = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes("$folder\out\ownimport.exe")).Contains('ThreadInsightRuntime.dll')
		& "$folder\out\ownimport.exe"
		if ($LASTEXITCODE -ne 0) { "ended with $LASTEXITCODE" } elseif ($uses -ne $on) { "uses the runtime: $uses" }
	}
	# Switched off, nothing of it is left: the project builds also without the runtime's folder.
	if (-not $problem -and -not $on -and (Get-Content "$folder\ownimport.vcxproj.user" -Raw) -match 'ThreadInsight') { $problem = 'something is left in the .user file' }
	if ($problem) { $failed++ }
	"$(if ($problem) { "FAILED ownimport, on $on`: $problem" } else { "ok     ownimport, on $on" })"
}
# The same import in the .vcxproj.user file itself, for this configuration only (it was overwritten and gone for good): counts while
# switched on, twice, and is there again as it was written when switched off, also when the extension had switched on.
$user = "$folder\ownimport.vcxproj.user"
$own = '$(MSBuildProjectDirectory)\userimport.targets'
Set-Content "$folder\userimport.targets" -Encoding UTF8 -Value ('<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003"><Import Project="ownimport.targets" />' +
	'<Target Name="UserImport" BeforeTargets="PrepareForBuild"><Message Importance="high" Text="the user import is read" /></Target></Project>')
$start = '<?xml version="1.0" encoding="utf-8"?><Project ToolsVersion="Current" xmlns="http://schemas.microsoft.com/developer/msbuild/2003"><PropertyGroup Condition="''$(Configuration)|$(Platform)''==''Debug|x64''">'
foreach ($case in @(@{ Name = 'by the script'; Has = "<ForceImportAfterCppTargets>$own</ForceImportAfterCppTargets>"; Steps = $true, $true, $false },
	@{ Name = 'by the extension'; Has = "<ThreadInsightEnabled>true</ThreadInsightEnabled><ThreadInsightThenImport>$own</ThreadInsightThenImport><ForceImportAfterCppTargets>C:\ThreadInsight.targets</ForceImportAfterCppTargets>"; Steps = @($false) })) {
	Set-Content $user -Encoding UTF8 -Value "$start$($case.Has)</PropertyGroup></Project>"
	$problem = $null
	foreach ($on in $case.Steps) {
		& "$PSScriptRoot\..\..\build\integration\Set-ThreadInsight.ps1" -Project "$folder\ownimport.vcxproj" -Enabled $on | Out-Null
		$out = & $msbuild "$folder\ownimport.vcxproj" -t:Rebuild -p:Configuration=Debug -p:Platform=x64 -nologo -v:m
		if ($LASTEXITCODE -ne 0 -or -not ($out -match 'the user import is read')) { $problem = "on $on`: not read, exit $LASTEXITCODE"; break }
		if (($out -match 'Thread::Insight: enabled').Count -ne [int]$on) { $problem = "on $on`: not what the build says"; break }
	}
	$text = Get-Content $user -Raw
	if (-not $problem -and ($text -match 'ThreadInsight' -or -not $text.Contains(">$own<"))) { $problem = "not as it was: $text" }
	if ($problem) { $failed++ }
	"$(if ($problem) { "FAILED import in the .user file, switched on $($case.Name): $problem" } else { "ok     import in the .user file, switched on $($case.Name)" })"
}
# Switched on by the extension (its properties in Visual Studio's own group), off by the script; a configuration with a space.
Set-Content $user -Encoding UTF8 -Value ('<?xml version="1.0" encoding="utf-8"?><Project ToolsVersion="Current" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">' +
	'<PropertyGroup Condition="''$(Configuration)|$(Platform)''==''Debug Editor|x64''"><LocalDebuggerCommandArguments>kept</LocalDebuggerCommandArguments><ThreadInsightEnabled>true</ThreadInsightEnabled></PropertyGroup></Project>')
& "$PSScriptRoot\..\..\build\integration\Set-ThreadInsight.ps1" -Project "$folder\ownimport.vcxproj" -Configuration 'Debug Editor' -Enabled $false | Out-Null
$text = Get-Content $user -Raw
if ($text -match 'ThreadInsight' -or $text -notmatch '>kept<') { $failed++; "FAILED script off after the extension: $text" } else { 'ok     script off after the extension' }
# Switched on as Debug, off as debug: the same configuration for MSBuild (it said "off" and stayed on).
Remove-Item $user
foreach ($case in @('Debug', $true), @('debug', $false)) {
	& "$PSScriptRoot\..\..\build\integration\Set-ThreadInsight.ps1" -Project "$folder\ownimport.vcxproj" -Configuration $case[0] -Enabled $case[1] | Out-Null
}
$text = Get-Content $user -Raw
if ($text -match 'ThreadInsight') { $failed++; "FAILED configuration in another spelling: $text" } else { 'ok     configuration in another spelling' }
# A read-only .user file: a warning and exit code 1, not "on".
(Get-Item $user).IsReadOnly = $true
$said = & powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "& '$PSScriptRoot\..\..\build\integration\Set-ThreadInsight.ps1' -Project '$folder\ownimport.vcxproj' -Enabled 1; exit `$LASTEXITCODE" | Out-String -Width 4096
$code = $LASTEXITCODE
(Get-Item $user).IsReadOnly = $false
if ($code -ne 1 -or $said -match 'Insight on for' -or $said -notmatch 'nothing changed') { $failed++; "FAILED script on a read-only file: exit $code, $said" } else { 'ok     script on a read-only file' }
exit $failed
