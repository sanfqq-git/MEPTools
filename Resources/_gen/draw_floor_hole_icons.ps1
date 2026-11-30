Add-Type -AssemblyName System.Drawing

function New-RoundedPath([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Draw-Icon([int]$S, [bool]$withGear, [string]$path) {
    $u = $S / 32.0
    $bmp = New-Object System.Drawing.Bitmap($S, $S, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $cBg1  = [System.Drawing.ColorTranslator]::FromHtml('#FBFDFF')
    $cBg2  = [System.Drawing.ColorTranslator]::FromHtml('#E3EBF4')
    $cEdge = [System.Drawing.ColorTranslator]::FromHtml('#BBCCDB')
    $cBand = [System.Drawing.ColorTranslator]::FromHtml('#C8D5E3')
    $cBandEdge = [System.Drawing.ColorTranslator]::FromHtml('#7B8A99')
    if ($S -le 16) {
        $cBand = [System.Drawing.ColorTranslator]::FromHtml('#B6C7D9')
        $cBandEdge = [System.Drawing.ColorTranslator]::FromHtml('#65757F')
    }
    $cHole = [System.Drawing.ColorTranslator]::FromHtml('#F4F8FC')
    $cPipe1 = [System.Drawing.ColorTranslator]::FromHtml('#3585CB')
    $cPipe2 = [System.Drawing.ColorTranslator]::FromHtml('#0C569F')

    # 1. 底板
    $bgPath = New-RoundedPath (0.7 * $u) (0.7 * $u) (30.6 * $u) (30.6 * $u) (5.6 * $u)
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(0, 0)),
        (New-Object System.Drawing.PointF(0, [single]$S)), $cBg1, $cBg2)
    $g.FillPath($bgBrush, $bgPath)
    $penEdge = New-Object System.Drawing.Pen($cEdge, [single]([Math]::Max(1.0, 0.9 * $u)))
    $g.DrawPath($penEdge, $bgPath)

    # 2. 楼板断面（水平带）
    $bandTop = 13.2 * $u; $bandBot = 18.8 * $u
    $bandL = 3.8 * $u;   $bandR = 28.2 * $u
    $bandBrush = New-Object System.Drawing.SolidBrush($cBand)
    $g.FillRectangle($bandBrush, $bandL, $bandTop, ($bandR - $bandL), ($bandBot - $bandTop))
    $penBand = New-Object System.Drawing.Pen($cBandEdge, [single]([Math]::Max(1.0, 0.85 * $u)))
    $g.DrawLine($penBand, $bandL, $bandTop, $bandR, $bandTop)
    $g.DrawLine($penBand, $bandL, $bandBot, $bandR, $bandBot)

    # 3. 洞口（板带中断）
    $holeL = 13.0 * $u; $holeR = 19.0 * $u
    $holeBrush = New-Object System.Drawing.SolidBrush($cHole)
    $g.FillRectangle($holeBrush, $holeL, $bandTop, ($holeR - $holeL), ($bandBot - $bandTop))
    $g.DrawLine($penBand, $holeL, $bandTop, $holeL, $bandBot)
    $g.DrawLine($penBand, $holeR, $bandTop, $holeR, $bandBot)

    # 4. 穿板 MEP（蓝管，压在洞口中，两侧留白=洞口）
    $pipeX = 14.1 * $u
    $pipeW = 3.8 * $u
    $pipeY = 3.6 * $u
    $pipeH = 24.8 * $u
    $pipePath = New-RoundedPath $pipeX $pipeY $pipeW $pipeH (1.0 * $u)
    $pA = New-Object System.Drawing.PointF($pipeX, 0)
    $pB = New-Object System.Drawing.PointF(($pipeX + $pipeW), 0)
    $pipeBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush($pA, $pB, $cPipe1, $cPipe2)
    $g.FillPath($pipeBrush, $pipePath)
    $penPipe = New-Object System.Drawing.Pen([System.Drawing.Color]::White, [single]([Math]::Max(1.0, 0.5 * $u)))
    $g.DrawPath($penPipe, $pipePath)

    # 5. 齿轮（设置）
    if ($withGear) {
        $cx = 24.0 * $u; $cy = 24.0 * $u
        $halo = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml('#F0F5FA'))
        $hr = 7.2 * $u
        $g.FillEllipse($halo, ($cx - $hr), ($cy - $hr), (2 * $hr), (2 * $hr))

        $gearBrush = New-Object System.Drawing.SolidBrush($cPipe2)
        $rr = 4.55 * $u
        $tw = 1.15 * $u
        $tl = 2.5 * $u
        for ($i = 0; $i -lt 8; $i++) {
            $state = $g.Save()
            $g.TranslateTransform($cx, $cy)
            $g.RotateTransform($i * 45.0)
            $g.FillRectangle($gearBrush, (-$tw), (-$rr), (2 * $tw), $tl)
            $g.Restore($state)
        }
        $g.FillEllipse($gearBrush, ($cx - 3.55 * $u), ($cy - 3.55 * $u), (7.1 * $u), (7.1 * $u))
        $g.FillEllipse($halo, ($cx - 1.55 * $u), ($cy - 1.55 * $u), (3.1 * $u), (3.1 * $u))
    }

    $g.Dispose()
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Output ("OK  " + $path)
}

$root = 'F:\0-Sanf\0-Src\MEPTools\Resources'
Draw-Icon 32 $false (Join-Path $root '开地孔_32.png')
Draw-Icon 16 $false (Join-Path $root '开地孔_16.png')
Draw-Icon 32 $true  (Join-Path $root '地孔设置_32.png')
Draw-Icon 16 $true  (Join-Path $root '地孔设置_16.png')
