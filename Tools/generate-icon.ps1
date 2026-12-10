$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$outPath = Join-Path $repo 'icon.png'

Add-Type -AssemblyName System.Drawing

$size = 256
$bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [System.Drawing.Graphics]::FromImage($bmp)
try {
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic

    # Deep midnight winter sky
    $skyRect = New-Object System.Drawing.Rectangle(0, 0, $size, $size)
    $skyBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.Point(0, 0)),
        (New-Object System.Drawing.Point(0, $size)),
        [System.Drawing.Color]::FromArgb(255, 6, 12, 30),
        [System.Drawing.Color]::FromArgb(255, 16, 36, 68))
    $g.FillRectangle($skyBrush, $skyRect)
    $skyBrush.Dispose()

    # Subtle background stars
    $starBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(160, 226, 238, 255))
    foreach ($pt in @(@(22, 28, 2), @(48, 18, 1), @(96, 26, 2), @(192, 22, 2), @(234, 42, 2), @(212, 74, 1), @(32, 86, 1), @(136, 16, 1))) {
        [float]$sx = $pt[0]
        [float]$sy = $pt[1]
        [float]$sd = [float]$pt[2] * 1.4
        $g.FillEllipse($starBrush, $sx, $sy, $sd, $sd)
    }
    $starBrush.Dispose()

    # Helper: radial bloom
    function Draw-Bloom([float]$cx, [float]$cy, [float]$r, $centerColor, $edgeColor) {
        $gp = New-Object System.Drawing.Drawing2D.GraphicsPath
        $gp.AddEllipse($cx - $r, $cy - $r, $r * 2, $r * 2)
        $pgb = New-Object System.Drawing.Drawing2D.PathGradientBrush($gp)
        $pgb.CenterColor = $centerColor
        $pgb.SurroundColors = @($edgeColor)
        $g.FillEllipse($pgb, $cx - $r, $cy - $r, $r * 2, $r * 2)
        $pgb.Dispose()
        $gp.Dispose()
    }

    # Main Golden Chrysanthemum burst (top-right)
    [float]$fx1 = 152.0
    [float]$fy1 = 78.0
    Draw-Bloom $fx1 $fy1 76 ([System.Drawing.Color]::FromArgb(175, 255, 195, 70)) ([System.Drawing.Color]::FromArgb(0, 255, 110, 20))

    $rayCount = 24
    for ($i = 0; $i -lt $rayCount; $i++) {
        [double]$ang = ($i / [double]$rayCount) * [Math]::PI * 2.0
        [float]$len = if ($i % 2 -eq 0) { 52.0 } else { 38.0 }
        [float]$ex = $fx1 + [float]([Math]::Cos($ang) * $len)
        [float]$ey = $fy1 + [float]([Math]::Sin($ang) * $len) + 5.0
        [float]$mx = $fx1 + [float]([Math]::Cos($ang) * ($len * 0.55))
        [float]$my = $fy1 + [float]([Math]::Sin($ang) * ($len * 0.55)) + 1.0

        $trailColor = if ($i % 3 -eq 0) {
            [System.Drawing.Color]::FromArgb(230, 255, 240, 175)
        } else {
            [System.Drawing.Color]::FromArgb(220, 255, 178, 52)
        }
        $pen = New-Object System.Drawing.Pen($trailColor, [float]2.2)
        $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $g.DrawBezier($pen, $fx1, $fy1, $mx, $my, $ex, $ey, $ex, [float]($ey + 4.0))
        $pen.Dispose()

        $tipBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 255, 250, 225))
        $g.FillEllipse($tipBrush, [float]($ex - 2.2), [float]($ey + 2.0), [float]4.4, [float]4.4)
        $tipBrush.Dispose()
    }
    Draw-Bloom $fx1 $fy1 18 ([System.Drawing.Color]::FromArgb(255, 255, 252, 232)) ([System.Drawing.Color]::FromArgb(0, 255, 210, 90))

    # Secondary Emerald & Ruby Peony burst (left)
    [float]$fx2 = 66.0
    [float]$fy2 = 104.0
    Draw-Bloom $fx2 $fy2 54 ([System.Drawing.Color]::FromArgb(145, 255, 65, 95)) ([System.Drawing.Color]::FromArgb(0, 255, 30, 60))

    for ($i = 0; $i -lt 16; $i++) {
        [double]$ang = ($i / 16.0) * [Math]::PI * 2.0
        [float]$ex = $fx2 + [float]([Math]::Cos($ang) * 34.0)
        [float]$ey = $fy2 + [float]([Math]::Sin($ang) * 34.0) + 2.5
        $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(220, 255, 72, 102), [float]1.9)
        $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $g.DrawLine($pen, $fx2, $fy2, $ex, $ey)
        $pen.Dispose()
    }
    for ($i = 0; $i -lt 12; $i++) {
        [double]$ang = (($i + 0.5) / 12.0) * [Math]::PI * 2.0
        [float]$ex = $fx2 + [float]([Math]::Cos($ang) * 18.0)
        [float]$ey = $fy2 + [float]([Math]::Sin($ang) * 18.0)
        $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(235, 55, 245, 130), [float]1.8)
        $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $g.DrawLine($pen, $fx2, $fy2, $ex, $ey)
        $pen.Dispose()
    }

    # Ascending comet streaks from boat mortar crate
    $ascentPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(150, 255, 210, 120), [float]2.2)
    $g.DrawBezier($ascentPen, [float]90, [float]186, [float]104, [float]146, [float]132, [float]110, $fx1, $fy1)
    $ascentPen.Dispose()

    # Ocean waves
    $seaBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.Point(0, 188)),
        (New-Object System.Drawing.Point(0, $size)),
        [System.Drawing.Color]::FromArgb(255, 12, 30, 56),
        [System.Drawing.Color]::FromArgb(255, 5, 12, 26))
    $seaPath = New-Object System.Drawing.Drawing2D.GraphicsPath
    $seaPath.AddBezier(0, 198, 56, 188, 118, 204, 178, 194)
    $seaPath.AddBezier(178, 194, 214, 188, 236, 196, 256, 194)
    $seaPath.AddLine(256, 256, 0, 256)
    $seaPath.CloseFigure()
    $g.FillPath($seaBrush, $seaPath)
    $seaBrush.Dispose()
    $seaPath.Dispose()

    # Festive reflections on water
    $goldRefl = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(100, 255, 190, 70))
    $g.FillEllipse($goldRefl, [float]($fx1 - 28), [float]196, [float]56, [float]10)
    $g.FillEllipse($goldRefl, [float]($fx1 - 18), [float]212, [float]36, [float]6)
    $goldRefl.Dispose()

    $rubyRefl = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(85, 255, 72, 102))
    $g.FillEllipse($rubyRefl, [float]($fx2 - 20), [float]198, [float]40, [float]8)
    $rubyRefl.Dispose()

    # Sailing vessel silhouette
    $boatBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 10, 16, 28))
    $hullPts = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF([float]62, [float]192)),
        (New-Object System.Drawing.PointF([float]120, [float]192)),
        (New-Object System.Drawing.PointF([float]110, [float]203)),
        (New-Object System.Drawing.PointF([float]70, [float]203))
    )
    $g.FillPolygon($boatBrush, $hullPts)
    $sailPts = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF([float]88, [float]190)),
        (New-Object System.Drawing.PointF([float]88, [float]150)),
        (New-Object System.Drawing.PointF([float]112, [float]184))
    )
    $g.FillPolygon($boatBrush, $sailPts)
    $jibPts = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF([float]85, [float]188)),
        (New-Object System.Drawing.PointF([float]85, [float]158)),
        (New-Object System.Drawing.PointF([float]67, [float]188))
    )
    $g.FillPolygon($boatBrush, $jibPts)
    $boatBrush.Dispose()

    $bmp.Save($outPath, [System.Drawing.Imaging.ImageFormat]::Png)
    Write-Host "Generated $outPath (${size}x${size})"
}
finally {
    $g.Dispose()
    $bmp.Dispose()
}
