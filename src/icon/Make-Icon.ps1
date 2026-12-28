# SPDX-License-Identifier: MIT
# Copyright (c) 2026 Jochen Baier

# The program's icon (src\ThreadInsight.App\ThreadInsight.ico): a cobalt-bordered white thread box with 3 right-aligned
# call-stack bars (steeper staircase: navy, cobalt, cyan). Pixel-snapped at 16x16 for the window title bar.
# Run it after a change of the drawing.
# The extension's picture (src\ThreadInsight.Vsix\ThreadInsight.png) is a file of its own, not drawn here.
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

function New-Brush([string]$hex) {
	$br = New-Object Windows.Media.SolidColorBrush ([Windows.Media.ColorConverter]::ConvertFromString($hex))
	$br.Freeze()
	$br
}
function New-Pen([string]$hex, [double]$w) {
	$p = New-Object Windows.Media.Pen (New-Brush $hex), $w
	$p.StartLineCap = [Windows.Media.PenLineCap]::Round
	$p.EndLineCap = [Windows.Media.PenLineCap]::Round
	$p.LineJoin = [Windows.Media.PenLineJoin]::Round
	$p.Freeze()
	$p
}

function New-Picture([int]$size) {
	$visual = New-Object Windows.Media.DrawingVisual
	$dc = $visual.RenderOpen()
	if ($size -eq 16) {
		# Pixel-exact 16x16: 1px cobalt border, 3 right-aligned 2px bars (widths 12, 8, 4 ending at x=13).
		[Windows.Media.RenderOptions]::SetEdgeMode($visual, [Windows.Media.EdgeMode]::Aliased)
		$dc.DrawRoundedRectangle((New-Brush '#FFFFFF'), (New-Pen '#1F6FEB' 1.0), (New-Object Windows.Rect 0.5, 0.5, 15, 15), 2.5, 2.5)
		$dc.DrawRectangle((New-Brush '#061A4D'), $null, (New-Object Windows.Rect 2, 3, 12, 2))
		$dc.DrawRectangle((New-Brush '#1F6FEB'), $null, (New-Object Windows.Rect 6, 7, 8, 2))
		$dc.DrawRectangle((New-Brush '#0EA5E9'), $null, (New-Object Windows.Rect 10, 11, 4, 2))
	} else {
		$dc.PushTransform((New-Object Windows.Media.ScaleTransform ($size / 64.0), ($size / 64.0)))
		$bw = if ($size -le 24) { 4.2 } else { 3.8 }
		$hb = $bw / 2.0
		$dc.DrawRoundedRectangle((New-Brush '#FFFFFF'), (New-Pen '#1F6FEB' $bw), (New-Object Windows.Rect $hb, $hb, (64 - $bw), (64 - $bw)), 12.0, 12.0)

		$h = 8.0; $r = 4.0; $xr = 53.0
		$dc.DrawRoundedRectangle((New-Brush '#061A4D'), $null, (New-Object Windows.Rect ($xr - 42.0), 13.0, 42.0, $h), $r, $r)
		$dc.DrawRoundedRectangle((New-Brush '#1F6FEB'), $null, (New-Object Windows.Rect ($xr - 29.0), 28.0, 29.0, $h), $r, $r)
		$dc.DrawRoundedRectangle((New-Brush '#0EA5E9'), $null, (New-Object Windows.Rect ($xr - 16.0), 43.0, 16.0, $h), $r, $r)
		$dc.Pop()
	}
	$dc.Close()
	$bitmap = New-Object Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
	$bitmap.Render($visual)
	$bitmap
}
function New-Png([int]$size) {
	$encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
	$encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create((New-Picture $size)))
	$stream = New-Object IO.MemoryStream
	$encoder.Save($stream)
	, $stream.ToArray()
}
# Below 256 pixels a bitmap (header, rows from the bottom up, an empty mask): not every program reads a PNG there.
function New-Bitmap([int]$size) {
	$straight = New-Object Windows.Media.Imaging.FormatConvertedBitmap (New-Picture $size), ([Windows.Media.PixelFormats]::Bgra32), $null, 0
	$pixels = New-Object byte[] (4 * $size * $size)
	$straight.CopyPixels($pixels, 4 * $size, 0)
	$stream = New-Object IO.MemoryStream
	$b = New-Object IO.BinaryWriter $stream
	$b.Write([uint32]40); $b.Write([int]$size); $b.Write([int](2 * $size)); $b.Write([uint16]1); $b.Write([uint16]32)
	foreach ($zero in 1..6) { $b.Write([uint32]0) }
	for ($y = $size - 1; $y -ge 0; $y--) { $b.Write($pixels, 4 * $size * $y, 4 * $size) }
	$b.Write((New-Object byte[] ([int][Math]::Ceiling($size / 32) * 4 * $size)))
	, $stream.ToArray()
}
$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = @($sizes | ForEach-Object { , $(if ($_ -eq 256) { New-Png $_ } else { New-Bitmap $_ }) })
$ico = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $ico
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$at = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
	$w.Write([byte]($sizes[$i] % 256)); $w.Write([byte]($sizes[$i] % 256)); $w.Write([uint16]0)
	$w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$at)
	$at += $images[$i].Length
}
foreach ($p in $images) { $w.Write([byte[]]$p) }
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot '..\ThreadInsight.App\ThreadInsight.ico'), $ico.ToArray())
