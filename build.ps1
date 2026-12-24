$ErrorActionPreference = "Stop"

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "Could not find .NET Framework C# compiler at $csc"
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$stageDir = Join-Path $root "_stage"
if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
New-Item -ItemType Directory -Path $stageDir | Out-Null

$icoPath = Join-Path $stageDir "app.ico"
$stageExe = Join-Path $stageDir "Audial.exe"
$outExe = Join-Path $root "Audial.exe"
$zipPath = Join-Path $root "Audial-Portable.zip"

# Generate multi-resolution Audial C1 app.ico inside staging folder
Add-Type -AssemblyName System.Drawing
function New-AppIcon([string]$Path) {
    $sizes = @(16, 32, 48, 256)
    $pngStreams = @()

    foreach ($sz in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap($sz, $sz)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.Clear([System.Drawing.Color]::Transparent)

        $pad = [float]($sz * 0.03)
        $w = [float]($sz - 2 * $pad)
        $cx = [float]($sz * 0.5)
        $cy = [float]($sz * 0.5)
        $compact = ($sz -le 36)

        # Rounded squircle
        $rad = [float]($w * 0.235)
        $d = [float]($rad * 2.0)
        $sq = New-Object System.Drawing.Drawing2D.GraphicsPath
        $sq.AddArc($pad, $pad, $d, $d, 180, 90)
        $sq.AddArc($pad + $w - $d, $pad, $d, $d, 270, 90)
        $sq.AddArc($pad + $w - $d, $pad + $w - $d, $d, $d, 0, 90)
        $sq.AddArc($pad, $pad + $w - $d, $d, $d, 90, 90)
        $sq.CloseFigure()

        $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            (New-Object System.Drawing.PointF($pad, $pad)),
            (New-Object System.Drawing.PointF($pad, [float]($pad + $w))),
            [System.Drawing.Color]::FromArgb(255, 29, 31, 39),
            [System.Drawing.Color]::FromArgb(255, 15, 16, 21)
        )
        $g.FillPath($bgBrush, $sq)
        $bgBrush.Dispose()

        $rimPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(52, 255, 255, 255), [Math]::Max(1.0, [float]($sz * 0.018)))
        $g.DrawPath($rimPen, $sq)
        $rimPen.Dispose()
        $sq.Dispose()

        $arcR = [float]($w * $(if ($compact) { 0.345 } else { 0.335 }))
        $minHW = [float]($w * $(if ($compact) { 0.022 } else { 0.015 }))
        $maxHW = [float]($w * $(if ($compact) { 0.088 } else { 0.072 }))

        # Recessed groove
        $gPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(34, 255, 255, 255), [float]($w * $(if ($compact) { 0.056 } else { 0.044 })))
        $gPen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $gPen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
        $g.DrawArc($gPen, [float]($cx - $arcR), [float]($cy - $arcR), [float]($arcR * 2), [float]($arcR * 2), 132, 276)
        $gPen.Dispose()

        # Tapered luminous volume sweep arc (135 deg -> +245 deg)
        $segs = 36
        $outer = New-Object 'System.Drawing.PointF[]' ($segs + 1)
        $innerRev = New-Object 'System.Drawing.PointF[]' ($segs + 1)
        for ($i = 0; $i -le $segs; $i++) {
            $u = [double]$i / $segs
            $ang = (135.0 + 245.0 * $u) * [Math]::PI / 180.0
            $hw = $minHW + ($maxHW - $minHW) * [Math]::Pow($u, 1.35)
            $cos = [Math]::Cos($ang)
            $sin = [Math]::Sin($ang)
            $outer[$i] = New-Object System.Drawing.PointF([float]($cx + ($arcR + $hw) * $cos), [float]($cy + ($arcR + $hw) * $sin))
            $innerRev[$segs - $i] = New-Object System.Drawing.PointF([float]($cx + ($arcR - $hw) * $cos), [float]($cy + ($arcR - $hw) * $sin))
        }
        $arcPath = New-Object System.Drawing.Drawing2D.GraphicsPath
        $arcPath.AddLines($outer)
        $arcPath.AddLines($innerRev)
        $arcPath.CloseFigure()

        $gRect = New-Object System.Drawing.RectangleF([float]($cx - $arcR - $maxHW), [float]($cy - $arcR - $maxHW), [float](($arcR + $maxHW) * 2), [float](($arcR + $maxHW) * 2))
        $arcBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            $gRect,
            [System.Drawing.Color]::FromArgb(255, 29, 185, 84),
            [System.Drawing.Color]::FromArgb(255, 92, 224, 134),
            315.0
        )
        $g.FillPath($arcBrush, $arcPath)
        $sAng = 135.0 * [Math]::PI / 180.0
        $g.FillEllipse($arcBrush, [float]($cx + $arcR * [Math]::Cos($sAng) - $minHW), [float]($cy + $arcR * [Math]::Sin($sAng) - $minHW), [float]($minHW * 2), [float]($minHW * 2))
        $eAng = 380.0 * [Math]::PI / 180.0
        $g.FillEllipse($arcBrush, [float]($cx + $arcR * [Math]::Cos($eAng) - $maxHW), [float]($cy + $arcR * [Math]::Sin($eAng) - $maxHW), [float]($maxHW * 2), [float]($maxHW * 2))
        $arcBrush.Dispose()
        $arcPath.Dispose()

        # Center dial core
        $dialR = [float]($arcR * $(if ($compact) { 0.55 } else { 0.585 }))
        $dBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            (New-Object System.Drawing.PointF($cx, [float]($cy - $dialR))),
            (New-Object System.Drawing.PointF($cx, [float]($cy + $dialR))),
            [System.Drawing.Color]::FromArgb(255, 42, 44, 54),
            [System.Drawing.Color]::FromArgb(255, 22, 24, 31)
        )
        $g.FillEllipse($dBrush, [float]($cx - $dialR), [float]($cy - $dialR), [float]($dialR * 2), [float]($dialR * 2))
        $dBrush.Dispose()
        $dPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(46, 255, 255, 255), [Math]::Max(0.8, [float]($sz * 0.015)))
        $g.DrawEllipse($dPen, [float]($cx - $dialR), [float]($cy - $dialR), [float]($dialR * 2), [float]($dialR * 2))
        $dPen.Dispose()

        # White pill notch at 20 deg
        $st = $g.Save()
        $g.TranslateTransform($cx, $cy)
        $g.RotateTransform(20.0)
        $nt = [float]([Math]::Max(1.6, $dialR * $(if ($compact) { 0.28 } else { 0.22 })))
        $nl = [float]($dialR * $(if ($compact) { 0.52 } else { 0.48 }))
        $nx = [float]($dialR * 0.30)
        $ny = [float](-$nt * 0.5)
        $np = New-Object System.Drawing.Drawing2D.GraphicsPath
        $np.AddArc($nx, $ny, $nt, $nt, 90, 180)
        $np.AddArc([float]($nx + $nl - $nt), $ny, $nt, $nt, 270, 180)
        $np.CloseFigure()
        $nBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(245, 248, 250, 255))
        $g.FillPath($nBrush, $np)
        $nBrush.Dispose()
        $np.Dispose()
        $g.Restore($st)

        $g.Dispose()

        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        $pngStreams += ,@($sz, $ms.ToArray())
        $ms.Dispose()
    }

    $fs = [System.IO.File]::Create($Path)
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([UInt16]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]$pngStreams.Count)

    $offset = 6 + (16 * $pngStreams.Count)
    foreach ($entry in $pngStreams) {
        $sz = $entry[0]
        $bytes = $entry[1]
        $bw.Write([Byte]($(if ($sz -ge 256) { 0 } else { $sz })))
        $bw.Write([Byte]($(if ($sz -ge 256) { 0 } else { $sz })))
        $bw.Write([Byte]0)
        $bw.Write([Byte]0)
        $bw.Write([UInt16]1)
        $bw.Write([UInt16]32)
        $bw.Write([UInt32]$bytes.Length)
        $bw.Write([UInt32]$offset)
        $offset += $bytes.Length
    }

    foreach ($entry in $pngStreams) {
        $bw.Write($entry[1])
    }

    $bw.Close()
    $fs.Close()
}

New-AppIcon -Path $icoPath

$sources = @(
    (Join-Path $root "src\AssemblyInfo.cs"),
    (Join-Path $root "src\Native.cs"),
    (Join-Path $root "src\Bindings.cs"),
    (Join-Path $root "src\Lang.cs"),
    (Join-Path $root "src\CoreAudio.cs"),
    (Join-Path $root "src\AudioMeter.cs"),
    (Join-Path $root "src\MediaController.cs"),
    (Join-Path $root "src\TrackMonitor.cs"),
    (Join-Path $root "src\AlbumArtProvider.cs"),
    (Join-Path $root "src\Updater.cs"),
    (Join-Path $root "src\ChangelogData.cs"),
    (Join-Path $root "src\InputHooks.cs"),
    (Join-Path $root "src\Gfx.cs"),
    (Join-Path $root "src\VolumeOsdForm.cs"),
    (Join-Path $root "src\FullscreenForm.cs"),
    (Join-Path $root "src\TrayMenuForm.cs"),
    (Join-Path $root "src\SettingsForm.cs"),
    (Join-Path $root "src\Settings.cs"),
    (Join-Path $root "src\Program.cs")
)

$fw = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
$winmd = "C:\Windows\System32\WinMetadata"
$fontDir = Join-Path $root "src\fonts"
$fontResources = @(
    "/resource:$(Join-Path $fontDir 'SpaceGrotesk-Regular.ttf'),SpaceGrotesk-Regular.ttf",
    "/resource:$(Join-Path $fontDir 'SpaceGrotesk-Medium.ttf'),SpaceGrotesk-Medium.ttf",
    "/resource:$(Join-Path $fontDir 'SpaceGrotesk-Bold.ttf'),SpaceGrotesk-Bold.ttf",
    "/resource:$(Join-Path $fontDir 'Doto-Rounded-Medium.ttf'),Doto-Rounded-Medium.ttf",
    "/resource:$(Join-Path $fontDir 'Doto-Rounded-SemiBold.ttf'),Doto-Rounded-SemiBold.ttf",
    "/resource:$(Join-Path $fontDir 'Oxanium-Regular.ttf'),Oxanium-Regular.ttf",
    "/resource:$(Join-Path $fontDir 'Oxanium-Medium.ttf'),Oxanium-Medium.ttf",
    "/resource:$(Join-Path $fontDir 'Oxanium-Bold.ttf'),Oxanium-Bold.ttf",
    "/resource:$(Join-Path $fontDir 'Unbounded-Regular.ttf'),Unbounded-Regular.ttf",
    "/resource:$(Join-Path $fontDir 'Unbounded-Medium.ttf'),Unbounded-Medium.ttf",
    "/resource:$(Join-Path $fontDir 'Unbounded-Bold.ttf'),Unbounded-Bold.ttf"
)

& $csc `
    /nologo `
    /target:winexe `
    /optimize+ `
    /platform:anycpu `
    /win32icon:$icoPath `
    /out:$stageExe `
    /r:System.dll `
    /r:System.Drawing.dll `
    /r:System.Windows.Forms.dll `
    /r:"$fw\System.Runtime.dll" `
    /r:"$fw\System.Runtime.InteropServices.WindowsRuntime.dll" `
    /r:"$fw\WPF\UIAutomationClient.dll" `
    /r:"$fw\WPF\UIAutomationTypes.dll" `
    /r:"$winmd\Windows.Foundation.winmd" `
    /r:"$winmd\Windows.Media.winmd" `
    /r:"$winmd\Windows.Storage.winmd" `
    @fontResources `
    @sources

if ($LASTEXITCODE -ne 0) {
    Remove-Item $stageDir -Recurse -Force
    throw "Compilation failed with exit code $LASTEXITCODE"
}

# Remove temp icon before zipping so ZIP only contains Audial.exe + README.txt
Remove-Item $icoPath -Force
Copy-Item (Join-Path $root "README.txt") (Join-Path $stageDir "README.txt") -Force

if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

$copied = $outExe
try {
    try {
        Copy-Item $stageExe $outExe -Force -ErrorAction Stop
    } catch {
        # Move locked exe out to %TEMP% (NTFS rename succeeds even on mapped executables)
        $tempOld = Join-Path $env:TEMP ("audial_old_" + [Guid]::NewGuid().ToString("N") + ".exe")
        Move-Item $outExe $tempOld -Force -ErrorAction Stop
        Copy-Item $stageExe $outExe -Force -ErrorAction Stop
    }
    # Clean up any leftover old exe variants so only ONE version exists in the folder
    Get-ChildItem -Path $root -Filter "Audial-*.exe" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue
    Get-ChildItem -Path $root -Filter "SpotifyVolumeKnob*.exe" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

    # Keep version.json in sync with the built executable (used as auto-update manifest fallback)
    $vi = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($outExe)
    $verShort = "{0}.{1}.{2}" -f $vi.FileMajorPart, $vi.FileMinorPart, $vi.FileBuildPart
    $sha256 = (Get-FileHash -Path $outExe -Algorithm SHA256).Hash.ToLowerInvariant()
    $manifest = @"
{
  "version": "$verShort",
  "tag": "v$verShort",
  "asset": "Audial.exe",
  "url": "https://github.com/SplxtSmly/Audial/releases/download/v$verShort/Audial.exe",
  "sha256": "$sha256"
}
"@
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText((Join-Path $root "version.json"), $manifest.Trim() + "`n", $utf8NoBom)
} finally {
    if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
}

Write-Host "Built: $copied"
Write-Host "ZIP:   $zipPath"
