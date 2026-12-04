# android-icons.ps1 - build the Android mipmap set from the generated PNGs.
#
# Why this exists: Android needs the launcher icon in five densities plus an
# adaptive foreground and a monochrome layer. make-icons.ps1 renders the big
# 432px masters; this script scales them down and drops them into the exact
# mipmap-* folders the manifest expects.
#
# Encoding note: UTF-8 with BOM and CRLF. Windows PowerShell 5.1 reads a
# BOM-less file as ANSI and breaks on non-ASCII paths. All output is Latin:
# a Cyrillic string turns into garbage in a cp866 console.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File tools\android-icons.ps1

[CmdletBinding()]
param(
    [string]$RepoRoot
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
}

$iconDir = Join-Path $RepoRoot 'assets\icon'
$resDir  = Join-Path $RepoRoot 'src\MMMM.Android\Resources'

if (-not (Test-Path -LiteralPath $iconDir)) {
    Write-Host "[ERROR] assets\icon not found. Run tools\make-icons.ps1 first."
    exit 1
}

$foreground = Join-Path $iconDir 'android-foreground-432.png'
$monochrome = Join-Path $iconDir 'android-monochrome-432.png'
$legacy     = Join-Path $iconDir 'mmmm-512.png'

foreach ($required in @($foreground, $monochrome, $legacy)) {
    if (-not (Test-Path -LiteralPath $required)) {
        Write-Host ("[ERROR] missing " + (Split-Path -Leaf $required) + " - run tools\make-icons.ps1 first.")
        exit 1
    }
}

Add-Type -AssemblyName System.Drawing

# Adaptive icon: 108dp base. Legacy launcher icon: 48dp base.
$densities = @(
    @{ Name = 'mdpi';    Adaptive = 108; Legacy = 48  },
    @{ Name = 'hdpi';    Adaptive = 162; Legacy = 72  },
    @{ Name = 'xhdpi';   Adaptive = 216; Legacy = 96  },
    @{ Name = 'xxhdpi';  Adaptive = 324; Legacy = 144 },
    @{ Name = 'xxxhdpi'; Adaptive = 432; Legacy = 192 }
)

function Resize-Png {
    param(
        [string]$Source,
        [string]$Destination,
        [int]$Size
    )

    $src = [System.Drawing.Image]::FromFile($Source)

    try {
        $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)

        try {
            $g.CompositingMode    = [System.Drawing.Drawing2D.CompositingMode]::SourceCopy
            $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
            $g.InterpolationMode  = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.SmoothingMode      = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $g.PixelOffsetMode    = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

            $g.DrawImage($src, (New-Object System.Drawing.Rectangle(0, 0, $Size, $Size)))
        }
        finally {
            $g.Dispose()
        }

        $dir = Split-Path -Parent $Destination
        if (-not (Test-Path -LiteralPath $dir)) {
            New-Item -ItemType Directory -Path $dir -Force | Out-Null
        }

        $bmp.Save($Destination, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
    }
    finally {
        $src.Dispose()
    }
}

$written = 0

foreach ($d in $densities) {
    $folder = Join-Path $resDir ('mipmap-' + $d.Name)

    Resize-Png -Source $foreground -Destination (Join-Path $folder 'appicon_foreground.png') -Size $d.Adaptive
    Resize-Png -Source $monochrome -Destination (Join-Path $folder 'appicon_monochrome.png') -Size $d.Adaptive
    Resize-Png -Source $legacy     -Destination (Join-Path $folder 'appicon.png')            -Size $d.Legacy
    Resize-Png -Source $legacy     -Destination (Join-Path $folder 'appicon_round.png')      -Size $d.Legacy

    Write-Host ("  mipmap-" + $d.Name + ": foreground " + $d.Adaptive + ", legacy " + $d.Legacy)
    $written += 4
}

Write-Host ("done: " + $written + " png files")
exit 0
