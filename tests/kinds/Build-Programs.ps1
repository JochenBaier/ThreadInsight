# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# Builds the example programs with the Thread::Insight hooks into build\kinds (Debug, x64), with the runtime in
# build\integration (src\ThreadInsight.Runtime\build.cmd builds it, run that first).
#
#   .\Build-Programs.ps1
#   .\Build-Programs.ps1 -BoostRoot C:\boost_1_92_0    the programs that use boost::asio too (remembered in build\kinds)
param([string]$BoostRoot)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$build = "$root\build\kinds"
# These stand for code the user did not build with hooks: the checks count on that.
$withoutHooks = 'feedasync', 'frame', 'quietpool', 'quietdeep', 'printersim', 'plainhost', 'ALL_BUILD', 'ZERO_CHECK'

$switch = "$root\build\integration\Set-ThreadInsight.ps1"
if (-not (Test-Path $switch)) { Write-Host 'No runtime in build\integration: run src\ThreadInsight.Runtime\build.cmd first.'; exit 1 }
$cmake = (Get-Command cmake.exe -ErrorAction SilentlyContinue).Source
if (-not $cmake) { $cmake = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -version '[17,18)' -find 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe' | Select-Object -First 1 }
if (-not $cmake) { Write-Host 'CMake was not found. See BUILD.md.'; exit 1 }

$arguments = @('-S', $PSScriptRoot, '-B', $build, '-G', 'Visual Studio 17 2022', '-A', 'x64')
if ($BoostRoot) { $arguments += "-DBOOST_ROOT=$($BoostRoot.Replace('\', '/'))" }
& $cmake @arguments
if ($LASTEXITCODE) { exit $LASTEXITCODE }
# Only where it is not so yet: a changed .user file makes its project build anew.
foreach ($project in Get-ChildItem "$build\*.vcxproj") {
	$user = "$($project.FullName).user"
	$is = (Test-Path $user) -and (Get-Content $user -Raw) -match '<ThreadInsightEnabled>true<'
	$should = $project.BaseName -notin $withoutHooks
	if ($is -ne $should) { & $switch -Project $project.FullName -Enabled $should }
}
& $cmake --build $build --config Debug --parallel
exit $LASTEXITCODE
