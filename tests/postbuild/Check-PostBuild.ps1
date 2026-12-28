# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# The build integration (src\integration\ThreadInsight.targets, as built into build\integration): a project that runs its
# program in a post-build step builds where no runtime is yet (the runtime must be next to the
# program by then), also in a configuration named with a small "debug"; a Release build and a 32-bit one are refused, each with its reason (the 32-bit one failed in the linker).
# Built with Clang, which has no /Gh and /GH: a warning says that there will be no calls; it builds, also with warnings as errors.
$ErrorActionPreference = 'Stop' # a missing viewer or program is a failure
$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -version '[17,18)' -find 'MSBuild\Current\Bin\MSBuild.exe' | Select-Object -First 1
$clang = Test-Path (Join-Path (Split-Path $msbuild) '..\..\Microsoft\VC\v170\Platforms\x64\PlatformToolsets\ClangCL')
if (-not $clang) { 'skipped Clang: not installed (Visual Studio Installer: C++ Clang tools for Windows)' }
$failed = 0
foreach ($case in @(@{ Configuration = 'Debug'; Builds = $true }, @{ Configuration = 'mydebug'; Builds = $true }, @{ Configuration = 'Release'; Error = 'THREADINSIGHT001' },
		@{ Configuration = 'Debug'; Platform = 'Win32'; Error = 'THREADINSIGHT002' }) + @(if ($clang) { @{ Configuration = 'Debug'; Toolset = 'ClangCL'; Builds = $true; Warning = 'THREADINSIGHT003' } })) {
	$dir = Join-Path $PSScriptRoot "..\..\build\postbuild\$($case.Configuration)$($case.Platform)$($case.Toolset)"
	$runtime = Join-Path $dir 'out\ThreadInsightRuntime.dll'
	if (Test-Path $runtime) { Remove-Item $runtime }
	$platform = if ($case.Platform) { $case.Platform } else { 'x64' }
	$toolset = if ($case.Toolset) { $case.Toolset } else { 'v143' }
	$out = & $msbuild "$PSScriptRoot\postbuild.vcxproj" -t:Rebuild "-p:Configuration=$($case.Configuration)" "-p:Platform=$platform" "-p:PlatformToolset=$toolset" "-p:PostBuildCheckDir=$dir" -nologo -v:m
	$built = $LASTEXITCODE -eq 0
	$ok = $built -eq [bool]$case.Builds -and ($built -or (($out -match $case.Error) -and -not ($out -match 'LNK\d+')))
	if ([bool]$case.Warning -ne [bool]($out -match 'THREADINSIGHT003')) { $ok = $false }
	# The command an error gives switches off what was refused (without the configuration it was Debug that it switched off).
	# As copied from the error into PowerShell: tried on a copy of the project.
	if ($case.Error) {
		$copy = Join-Path $dir 'copy.vcxproj'
		Copy-Item "$PSScriptRoot\postbuild.vcxproj" $copy -Force
		& "$PSScriptRoot\..\..\src\integration\Set-ThreadInsight.ps1" -Project $copy -Configuration $case.Configuration -Platform $platform -Enabled $true | Out-Null
		$on = (Get-Content "$copy.user" -Raw) -match 'ThreadInsightEnabled>true'
		if ("$out" -match '& ".+?\\Set-ThreadInsight\.ps1" -Project ".+?" -Configuration ".+?" -Platform ".+?" -Enabled \$false') {
			Invoke-Expression ($Matches[0] -replace '-Project ".+?"', "-Project '$copy'") | Out-Null
		}
		if (-not $on -or (Get-Content "$copy.user" -Raw) -match 'ThreadInsightEnabled>true') { $ok = $false; 'the command in the error does not switch it off' }
	}
	if (-not $ok) { $failed++; $out | Select-Object -Last 6 }
	"$(if ($ok) { 'ok    ' } else { 'FAILED' }) $($case.Configuration)|$platform, $toolset`: $(if ($built) { 'built, the program ran after it' } else { 'not built' })"
}
exit $failed
