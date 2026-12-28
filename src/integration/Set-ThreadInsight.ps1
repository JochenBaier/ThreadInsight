# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# Switches ThreadInsight hooks on or off for one configuration of C++ projects, by editing their
# .vcxproj.user files (the project files stay untouched). Stand-in for the VS extension's toggle.
# Rebuild the projects afterwards: Visual Studio's fast up-to-date check doesn't notice the change.
#
# Examples:
#   .\Set-ThreadInsight.ps1 -Project build\*.vcxproj -Configuration Debug -Enabled $true
#   .\Set-ThreadInsight.ps1 -Project C:\work\MyApp -Enabled $true    (a folder: every .vcxproj below it)
param(
	[Parameter(Mandatory)][string[]]$Project,
	[string]$Configuration = "Debug",
	[string]$Platform = "x64",
	[Parameter(Mandatory)][bool]$Enabled
)
$ns = "http://schemas.microsoft.com/developer/msbuild/2003"
$targets = Join-Path $PSScriptRoot "ThreadInsight.targets"
$condition = "'`$(Configuration)|`$(Platform)'=='$Configuration|$Platform'"

$files = foreach ($path in (Resolve-Path $Project | ForEach-Object Path)) {
	if (Test-Path $path -PathType Container) {
		# Not CMake's own helper projects (compiler checks).
		Get-ChildItem $path -Recurse -Filter *.vcxproj | Where-Object { $_.FullName -notmatch '\\CMakeFiles\\' } | ForEach-Object FullName
	} else {
		$path
	}
}

if (-not $files) {
	# Nothing to switch: say so (silence looked as if it had worked).
	Write-Warning ("No .vcxproj file found in: {0}. Give the folder with the .vcxproj files (for CMake: the build folder) or a .vcxproj file." -f ($Project -join ", "))
	exit 1
}
$failed = 0
foreach ($file in $files) {
	if ($file -notlike "*.vcxproj") {
		Write-Warning "$file is not a .vcxproj file: skipped (give the project files, or the folder they are in)."
		continue
	}
	$user = "$file.user"
	$xml = New-Object System.Xml.XmlDocument
	$xml.PreserveWhitespace = $false
	$xml.XmlResolver = $null # reads no other file the XML names
	if (Test-Path $user) {
		$xml.Load($user)
	} elseif (-not $Enabled) {
		"{0}: Thread::Insight is not on" -f (Split-Path $file -Leaf)
		continue
	} else {
		$xml.AppendChild($xml.CreateXmlDeclaration("1.0", "utf-8", $null)) | Out-Null
		$root = $xml.CreateElement("Project", $ns)
		$root.SetAttribute("ToolsVersion", "Current")
		$xml.AppendChild($root) | Out-Null
	}
	$root = $xml.DocumentElement
	$m = New-Object System.Xml.XmlNamespaceManager $xml.NameTable
	$m.AddNamespace("m", $ns)

	# An import that this file itself sets for the configuration: kept as it is written while Thread::Insight is on
	# (ThreadInsightThenImport, also by the extension), and put back when it is switched off.
	$projects = '$(ForceImportAfterCppTargets)' # (the project's)
	$own = $null
	foreach ($other in @($root.SelectNodes("m:PropertyGroup", $m))) {
		if ($other.GetAttribute("Condition").Replace(" ", "") -ne $condition.Replace(" ", "")) { continue }
		foreach ($name in "ThreadInsightThenImport", "ForceImportAfterCppTargets") {
			foreach ($old in @($other.SelectNodes("m:$name", $m))) {
				if ($old.InnerText -and $old.InnerText -ne $projects -and $old.InnerText -notlike "*ThreadInsight.targets") { $own = $old.InnerText }
			}
		}
	}

	# One PropertyGroup per configuration, labelled so it can be found again; none while disabled.
	# (Compared as MSBuild does, debug is Debug: XPath does not.)
	foreach ($group in @($root.SelectNodes("m:PropertyGroup[@Label='ThreadInsight']", $m))) {
		if ($group.GetAttribute("Condition").Replace(" ", "") -eq $condition.Replace(" ", "")) { $root.RemoveChild($group) | Out-Null }
	}
	if ($Enabled) {
		$group = $xml.CreateElement("PropertyGroup", $ns)
		$group.SetAttribute("Condition", $condition)
		$group.SetAttribute("Label", "ThreadInsight")
		$root.AppendChild($group) | Out-Null
		# Properties only: Visual Studio drops an <Import> when it saves the file. The project's own import, if it has one,
		# comes first (this file is read after the project): ThreadInsight.targets imports it.
		foreach ($entry in @("ThreadInsightEnabled", "true"), @("ThreadInsightThenImport", $(if ($own) { $own } else { $projects })),
			@("ForceImportAfterCppTargets", $targets)) {
			$property = $xml.CreateElement($entry[0], $ns)
			$property.InnerText = $entry[1]
			$group.AppendChild($property) | Out-Null
		}
	}
	# The extension's properties for this configuration would be read as well, before or after these.
	$back = $null
	foreach ($other in @($root.SelectNodes("m:PropertyGroup[not(@Label='ThreadInsight')]", $m))) {
		if ($other.GetAttribute("Condition").Replace(" ", "") -ne $condition.Replace(" ", "")) { continue }
		$back = $other
		foreach ($name in "ThreadInsightEnabled", "ThreadInsightLinkOnly", "ThreadInsightByHand", "ThreadInsightThenImport", "ForceImportAfterCppTargets") {
			foreach ($old in @($other.SelectNodes("m:$name", $m))) { $other.RemoveChild($old) | Out-Null }
		}
	}
	if ($own -and -not $Enabled) {
		if (-not $back) {
			$back = $xml.CreateElement("PropertyGroup", $ns)
			$back.SetAttribute("Condition", $condition)
			$root.AppendChild($back) | Out-Null
		}
		$property = $xml.CreateElement("ForceImportAfterCppTargets", $ns)
		$property.InnerText = $own
		$back.AppendChild($property) | Out-Null
	}
	# An import written by an older version of this script.
	$import = $root.SelectSingleNode("m:Import[@Label='ThreadInsight']", $m)
	if ($import) { $root.RemoveChild($import) | Out-Null }

	try { $xml.Save($user) }
	catch {
		Write-Warning ("{0}: nothing changed, {1} can't be written (read-only?): {2}" -f (Split-Path $file -Leaf), $user, $_.Exception.GetBaseException().Message)
		$failed++
		continue
	}
	"{0}: Thread::Insight {1} for {2}|{3}" -f (Split-Path $file -Leaf), ($(if ($Enabled) { "on" } else { "off" })), $Configuration, $Platform
}
if ($failed) { exit 1 }
