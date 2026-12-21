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
$stageExe = Join-Path $stageDir "SpotifyVolumeKnob.exe"
$outExe = Join-Path $root "SpotifyVolumeKnob.exe"
$zipPath = Join-Path $root "SpotifyVolumeKnob-Portable.zip"

# Generate multi-resolution app.ico inside staging folder
Add-Type -AssemblyName System.Drawing
function New-AppIcon([string]$Path) {
    $sizes = @(16, 32, 48, 256)
    $pngStreams = @()

    foreach ($sz in $sizes) {
        $bmp = New-Object System.Drawing.Bitmap($sz, $sz)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.Clear([System.Drawing.Color]::Transparent)

        $pad = [float]($sz * 0.04)
        $diam = [float]($sz - 2 * $pad)
        $brush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(29, 185, 84))
        $g.FillEllipse($brush, $pad, $pad, $diam, $diam)
        $brush.Dispose()

        $penWidth = [Math]::Max(1.5, [float]($sz * 0.085))
        $pen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(18, 18, 18), $penWidth)
        $pen.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
        $pen.EndCap = [System.Drawing.Drawing2D.LineCap]::Round

        $g.DrawArc($pen, [float]($sz * 0.22), [float]($sz * 0.25), [float]($sz * 0.56), [float]($sz * 0.34), 225, 90)
        $g.DrawArc($pen, [float]($sz * 0.28), [float]($sz * 0.41), [float]($sz * 0.44), [float]($sz * 0.28), 225, 90)
        $g.DrawArc($pen, [float]($sz * 0.34), [float]($sz * 0.56), [float]($sz * 0.32), [float]($sz * 0.22), 225, 90)

        $pen.Dispose()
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

# Remove temp icon before zipping so ZIP only contains SpotifyVolumeKnob.exe + README.txt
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
        $tempOld = Join-Path $env:TEMP ("svk_old_" + [Guid]::NewGuid().ToString("N") + ".exe")
        Move-Item $outExe $tempOld -Force -ErrorAction Stop
        Copy-Item $stageExe $outExe -Force -ErrorAction Stop
    }
    # Clean up any leftover old exe variants so only ONE version exists in the folder
    Get-ChildItem -Path $root -Filter "SpotifyVolumeKnob-*.exe" -ErrorAction SilentlyContinue | Remove-Item -Force -ErrorAction SilentlyContinue

    # Keep version.json in sync with the built executable (used as auto-update manifest fallback)
    $vi = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($outExe)
    $verShort = "{0}.{1}.{2}" -f $vi.FileMajorPart, $vi.FileMinorPart, $vi.FileBuildPart
    $sha256 = (Get-FileHash -Path $outExe -Algorithm SHA256).Hash.ToLowerInvariant()
    $manifest = @"
{
  "version": "$verShort",
  "tag": "v$verShort",
  "asset": "SpotifyVolumeKnob.exe",
  "url": "https://github.com/NoelDeinhammer/SpotiDial/releases/download/v$verShort/SpotifyVolumeKnob.exe",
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
