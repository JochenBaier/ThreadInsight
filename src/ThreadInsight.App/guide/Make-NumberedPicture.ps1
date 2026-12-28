# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# Makes docs\images\guide.png: workspace-light.png with the regions framed and numbered as in Help > Workspace guide
# (the places are read from ..\GuideDialog.cs). Run it after Make-GuidePictures.ps1.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$invariant = [Globalization.CultureInfo]::InvariantCulture
$places = [regex]::Matches([IO.File]::ReadAllText("$PSScriptRoot\..\GuideDialog.cs"), 'new Rect\((\d+), (\d+), (\d+), (\d+)\), new Point\((\d+), (\d+)\)')
if ($places.Count -eq 0) { throw 'No places found in GuideDialog.cs.' }
$from = [Drawing.Image]::FromFile("$PSScriptRoot\workspace-light.png")
$picture = New-Object Drawing.Bitmap $from.Width, $from.Height
$g = [Drawing.Graphics]::FromImage($picture)
$g.SmoothingMode = 'AntiAlias'
$g.TextRenderingHint = 'AntiAliasGridFit'
$g.DrawImage($from, 0, 0, $from.Width, $from.Height)
$mark = [Drawing.ColorTranslator]::FromHtml('#C77700') # Theme.cs: WarnLine, light
$pen = New-Object Drawing.Pen $mark, 4
$fill = New-Object Drawing.SolidBrush $mark
$font = New-Object Drawing.Font 'Segoe UI Semibold', 28, ([Drawing.FontStyle]::Regular), ([Drawing.GraphicsUnit]::Pixel)
$middle = New-Object Drawing.StringFormat
$middle.Alignment = 'Center'
$middle.LineAlignment = 'Center'
foreach ($p in $places) {
	$x, $y, $w, $h = 1..4 | ForEach-Object { [int]$p.Groups[$_].Value }
	$frame = New-Object Drawing.Drawing2D.GraphicsPath
	$frame.AddArc($x, $y, 16, 16, 180, 90)
	$frame.AddArc($x + $w - 16, $y, 16, 16, 270, 90)
	$frame.AddArc($x + $w - 16, $y + $h - 16, 16, 16, 0, 90)
	$frame.AddArc($x, $y + $h - 16, 16, 16, 90, 90)
	$frame.CloseFigure()
	$g.DrawPath($pen, $frame)
}
$n = 0
foreach ($p in $places) {
	$at = New-Object Drawing.RectangleF ([int]$p.Groups[5].Value - 23), ([int]$p.Groups[6].Value - 23), 46, 46
	$g.FillEllipse($fill, $at)
	$g.DrawString((++$n).ToString($invariant), $font, [Drawing.Brushes]::White, $at, $middle)
}
$picture.Save([IO.Path]::GetFullPath("$PSScriptRoot\..\..\..\docs\images\guide.png"), [Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $picture.Dispose(); $from.Dispose()
"docs\images\guide.png: $n regions"
