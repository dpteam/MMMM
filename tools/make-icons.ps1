# make-icons.ps1 - render PNG / ICO assets from assets\icon.svg.
#
# Why a browser and not an image library:
#   * the project forbids extra NuGet packages and third party exe files;
#   * the BCL ships no SVG rasterizer, and redrawing the mark with GDI+ would
#     create a second source of truth for the geometry - the SVG would stop
#     being the master and the two would drift apart silently;
#   * Edge or Chrome is already on every Windows box and its headless
#     screenshot mode renders gradients, alpha and filters exactly as the
#     browser does.
#
# Reliability note: headless Edge on a non-Desktop SKU (Server, stripped VM)
# stalls on roughly half of its launches. The script therefore tries Edge
# first and falls back to Chrome, then remembers whichever one worked. Use
# -ForceEdge to disable the fallback.
#
# Encoding note: this file must stay UTF-8 with BOM and CRLF line endings.
# Windows PowerShell 5.1 reads BOM-less UTF-8 as ANSI and mangles paths.
# All comments and output strings are intentionally Latin only: a Cyrillic
# string turns into garbage in a cmd.exe console with codepage 866.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File tools\make-icons.ps1
#
# Optional:
#   -AssetsDir <path>    override the assets folder (default: <repo>\assets)
#   -InsetPercent <n>    adaptive icon padding per side, default 25
#   -ForceEdge           never fall back to Chrome

[CmdletBinding()]
param(
    [string]$AssetsDir,
    [int]$InsetPercent = 25,
    [switch]$ForceEdge
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot  = Split-Path -Parent $scriptDir
if ([string]::IsNullOrWhiteSpace($AssetsDir)) {
    $AssetsDir = Join-Path $repoRoot 'assets'
}

$iconDir = Join-Path $AssetsDir 'icon'
$iconSvg = Join-Path $AssetsDir 'icon.svg'
$monoSvg = Join-Path $AssetsDir 'icon-monochrome.svg'

$pngSizes = @(16, 32, 48, 64, 128, 256, 512)
$icoSizes = @(16, 32, 48, 64, 128, 256)
$adaptive = 432

# --- browser discovery ------------------------------------------------------

function Find-Browsers {
    # Edge first: it ships with Windows 10 and 11 and needs no download.
    # Chrome second: a fallback for machines where Edge headless misbehaves.
    $groups = @(
        @(
            (Join-Path $env:ProgramFiles 'Microsoft\Edge\Application\msedge.exe'),
            (Join-Path ${env:ProgramFiles(x86)} 'Microsoft\Edge\Application\msedge.exe'),
            (Join-Path $env:LOCALAPPDATA 'Microsoft\Edge\Application\msedge.exe')
        ),
        @(
            (Join-Path $env:ProgramFiles 'Google\Chrome\Application\chrome.exe'),
            (Join-Path ${env:ProgramFiles(x86)} 'Google\Chrome\Application\chrome.exe'),
            (Join-Path $env:LOCALAPPDATA 'Google\Chrome\Application\chrome.exe')
        )
    )

    $found = New-Object System.Collections.Generic.List[string]
    foreach ($group in $groups) {
        foreach ($path in $group) {
            if ($path -and (Test-Path -LiteralPath $path) -and -not $found.Contains($path)) {
                $found.Add($path)
            }
        }
    }

    if ($found.Count -eq 0) {
        # Last resort: whatever the registry says the default browser binary is.
        $keys = @(
            'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\msedge.exe',
            'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe'
        )
        foreach ($key in $keys) {
            if (Test-Path -LiteralPath $key) {
                $path = (Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue).'(default)'
                if ($path -and (Test-Path -LiteralPath $path)) { $found.Add($path) }
            }
        }
    }

    return $found
}

# --- PNG header reader ------------------------------------------------------
# No System.Drawing: it drags in GDI+ and fails on Server Core. The IHDR
# chunk is at a fixed offset, so four bytes per dimension is all we need.

function Get-PngSize {
    param([string]$Path)

    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -lt 24) { throw 'file is shorter than a PNG header' }
    if ($bytes[0] -ne 0x89 -or $bytes[1] -ne 0x50) { throw 'not a PNG' }

    $width  = ([int]$bytes[16] -shl 24) -bor ([int]$bytes[17] -shl 16) -bor ([int]$bytes[18] -shl 8) -bor [int]$bytes[19]
    $height = ([int]$bytes[20] -shl 24) -bor ([int]$bytes[21] -shl 16) -bor ([int]$bytes[22] -shl 8) -bor [int]$bytes[23]

    return @{ Width = $width; Height = $height }
}

# --- one SVG -> PNG render --------------------------------------------------

function Invoke-SvgRender {
    param(
        [string]$Browser,
        [string]$SvgPath,
        [int]$Size,
        [string]$OutPath,
        [double]$Inset,
        [string]$WorkDir
    )

    $raw = [System.IO.File]::ReadAllText($SvgPath)
    $match = [regex]::Match($raw, '(?s)<svg\b[^>]*>(.*)</svg>')
    if (-not $match.Success) {
        throw "no <svg> root element in $SvgPath"
    }

    # Inline the body so gradients, filters and <use> keep working after the
    # outer wrapper is replaced. An <img src> reference would break on file://.
    $inner = $match.Groups[1].Value

    if ($Inset -le 0) {
        $body = '<svg xmlns="http://www.w3.org/2000/svg" width="' + $Size + '" height="' + $Size +
                '" viewBox="0 0 512 512">' + $inner + '</svg>'
    }
    else {
        # Android adaptive icons only show the centre of the canvas, so the
        # mark is drawn smaller and centred instead of touching the edges.
        $pad     = [int][math]::Round($Size * $Inset)
        $content = $Size - (2 * $pad)
        $body = '<svg xmlns="http://www.w3.org/2000/svg" width="' + $Size + '" height="' + $Size +
                '" viewBox="0 0 ' + $Size + ' ' + $Size + '">' +
                '<svg x="' + $pad + '" y="' + $pad + '" width="' + $content + '" height="' + $content +
                '" viewBox="0 0 512 512">' + $inner + '</svg></svg>'
    }

    $html = '<!doctype html><html><head><meta charset="utf-8"><style>' +
            'html,body{margin:0;padding:0;background:transparent;overflow:hidden}' +
            'svg{display:block}</style></head><body>' + $body + '</body></html>'

    $stamp    = [guid]::NewGuid().ToString('N')
    $htmlPath = Join-Path $WorkDir ('render-' + $stamp + '.html')
    [System.IO.File]::WriteAllText($htmlPath, $html, (New-Object System.Text.UTF8Encoding($false)))

    if (Test-Path -LiteralPath $OutPath) {
        Remove-Item -LiteralPath $OutPath -Force
    }

    # A fresh profile per launch: the browser is a singleton, and a shared
    # profile makes the next launch hand the URL to the previous (dead)
    # process and silently produce no screenshot at all.
    $profileDir = Join-Path $WorkDir ('profile-' + $stamp)
    $outLog     = Join-Path $WorkDir ('browser-' + $stamp + '.out')
    $errLog     = $outLog + '.err'

    $browserArgs = @(
        '--headless'
        '--disable-gpu'
        '--hide-scrollbars'
        '--mute-audio'
        '--no-first-run'
        '--no-default-browser-check'
        '--disable-extensions'
        '--disable-sync'
        '--disable-background-networking'
        '--force-device-scale-factor=1'
        '--force-color-profile=srgb'
        '--default-background-color=00000000'
        '--run-all-compositor-stages-before-draw'
        ('--user-data-dir=' + $profileDir)
        ('--window-size=' + $Size + ',' + $Size)
        ('--screenshot=' + $OutPath)
        ('file:///' + ($htmlPath -replace '\\', '/'))
    )

    # Deliberately not -Wait: the browser leaves helper processes behind and
    # -Wait blocks on the whole tree, which never settles in headless mode.
    $proc = Start-Process -FilePath $Browser -ArgumentList $browserArgs -PassThru `
                          -RedirectStandardError $errLog -RedirectStandardOutput $outLog -WindowStyle Hidden

    # A file that exists is not yet a file that is finished: the encoder writes
    # it in passes, so only a PNG whose header already reports the expected
    # size counts as done. Killing the browser earlier truncates the image.
    $deadline = (Get-Date).AddSeconds(25)
    $valid    = $null
    $lastSeen = 'nothing written'
    while ((Get-Date) -lt $deadline) {
        if (Test-Path -LiteralPath $OutPath) {
            $len = (Get-Item -LiteralPath $OutPath).Length
            if ($len -gt 100) {
                try {
                    $probe = Get-PngSize -Path $OutPath
                    if ($probe.Width -eq $Size -and $probe.Height -eq $Size) {
                        $valid = $probe
                        break
                    }
                    $lastSeen = "$($probe.Width)x$($probe.Height) instead of $($Size)x$($Size)"
                }
                catch {
                    $lastSeen = "$len bytes, header still incomplete"
                }
            }
            else {
                $lastSeen = "$len bytes"
            }
        }
        Start-Sleep -Milliseconds 120
    }

    # Kill this launch's whole process tree; it must not leak into the next.
    Get-CimInstance Win32_Process -Filter "Name='msedge.exe' OR Name='chrome.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains($profileDir) } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    if (-not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    }
    Start-Sleep -Milliseconds 120
    Remove-Item -LiteralPath $profileDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $htmlPath -Force -ErrorAction SilentlyContinue

    if (-not $valid) {
        $tail = ''
        foreach ($candidateLog in @($errLog, $outLog)) {
            if (Test-Path -LiteralPath $candidateLog) {
                $part = ([System.IO.File]::ReadAllText($candidateLog)).Trim()
                if ($part.Length -gt 0) { $tail += ' ' + $part }
            }
        }
        if ($tail.Length -gt 300) { $tail = $tail.Substring(0, 300) }
        throw ("no usable screenshot ({0}).{1}" -f $lastSeen, $tail)
    }

    return $valid
}

# --- ICO container ----------------------------------------------------------
# ICO is a 6 byte header plus one 16 byte directory record per image, then the
# payloads. Since Vista every Windows version accepts PNG payloads, so the PNG
# bytes are copied verbatim and no BMP re-encoding is needed. A size of 256 is
# stored as 0 in the single byte width/height field.

function Write-Ico {
    param(
        [string[]]$PngPaths,
        [int[]]$Sizes,
        [string]$OutPath
    )

    if ($PngPaths.Count -ne $Sizes.Count) {
        throw 'PngPaths and Sizes must have the same length.'
    }

    $blobs = New-Object System.Collections.Generic.List[byte[]]
    foreach ($path in $PngPaths) {
        $blobs.Add([System.IO.File]::ReadAllBytes($path))
    }

    $offset = 6 + (16 * $PngPaths.Count)

    $stream = New-Object System.IO.MemoryStream
    $writer = New-Object System.IO.BinaryWriter($stream)

    try {
        $writer.Write([UInt16]0)                # reserved
        $writer.Write([UInt16]1)                # type: 1 = icon
        $writer.Write([UInt16]$PngPaths.Count)  # image count

        for ($i = 0; $i -lt $PngPaths.Count; $i++) {
            # 256 does not fit in a byte, and the format encodes it as 0.
            $byteDim = 0
            if ($Sizes[$i] -lt 256) { $byteDim = $Sizes[$i] }

            $writer.Write([Byte]$byteDim)       # width
            $writer.Write([Byte]$byteDim)       # height
            $writer.Write([Byte]0)              # palette colours
            $writer.Write([Byte]0)              # reserved
            $writer.Write([UInt16]1)            # colour planes
            $writer.Write([UInt16]32)           # bits per pixel
            $writer.Write([UInt32]$blobs[$i].Length)
            $writer.Write([UInt32]$offset)
            $offset += $blobs[$i].Length
        }

        foreach ($blob in $blobs) {
            $writer.Write($blob)
        }

        $writer.Flush()
        [System.IO.File]::WriteAllBytes($OutPath, $stream.ToArray())
    }
    finally {
        $writer.Dispose()
        $stream.Dispose()
    }
}

# --- main -------------------------------------------------------------------

$browsers = Find-Browsers
if ($browsers.Count -eq 0) {
    Write-Host '[ERROR] neither Microsoft Edge nor Google Chrome was found.'
    Write-Host 'Checked:'
    Write-Host '  %ProgramFiles%\Microsoft\Edge\Application\msedge.exe'
    Write-Host '  %ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe'
    Write-Host '  %LOCALAPPDATA%\Microsoft\Edge\Application\msedge.exe'
    Write-Host '  %ProgramFiles%\Google\Chrome\Application\chrome.exe'
    Write-Host '  %ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe'
    Write-Host '  %LOCALAPPDATA%\Google\Chrome\Application\chrome.exe'
    Write-Host 'Install Edge (it ships with Windows 10 and 11) and run this script again.'
    exit 1
}
if ($ForceEdge) { $browsers = @($browsers[0]) }

foreach ($svg in @($iconSvg, $monoSvg)) {
    if (-not (Test-Path -LiteralPath $svg)) {
        Write-Host ('[ERROR] missing SVG source: ' + $svg)
        exit 1
    }
}

Write-Host 'MMMM icons'
Write-Host '------------------------------------------------------------------'
Write-Host ('  assets  : ' + $AssetsDir)
Write-Host ('  browsers: ' + (($browsers | ForEach-Object { Split-Path -Leaf $_ }) -join ', '))

if (-not (Test-Path -LiteralPath $iconDir)) {
    New-Item -ItemType Directory -Path $iconDir -Force | Out-Null
}

$workDir = Join-Path ([System.IO.Path]::GetTempPath()) ('mmmm-icons-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workDir -Force | Out-Null

# Renders through the browser list. Once a browser proves itself it moves to
# the front, so the remaining sizes do not pay for failed attempts.
$script:activeBrowser = $null

function Render-Svg {
    param(
        [string]$SvgPath,
        [int]$Size,
        [string]$OutPath,
        [double]$Inset = 0
    )

    $order = @($browsers)
    if ($script:activeBrowser) {
        $order = @($script:activeBrowser) + @($browsers | Where-Object { $_ -ne $script:activeBrowser })
    }

    $errors = New-Object System.Collections.Generic.List[string]
    foreach ($browser in $order) {
        try {
            $info = Invoke-SvgRender -Browser $browser -SvgPath $SvgPath -Size $Size -OutPath $OutPath `
                                     -Inset $Inset -WorkDir $workDir
            $script:activeBrowser = $browser
            return $info
        }
        catch {
            $errors.Add((Split-Path -Leaf $browser) + ': ' + $_.Exception.Message)
        }
    }

    throw ('all browsers failed for {0} at {1}px -> {2}' -f (Split-Path -Leaf $SvgPath), $Size, ($errors -join ' | '))
}

$created = 0

try {
    $icoPaths = New-Object System.Collections.Generic.List[string]
    $icoSizesFound = New-Object System.Collections.Generic.List[int]

    foreach ($size in $pngSizes) {
        $name = 'mmmm-' + $size + '.png'
        $out  = Join-Path $iconDir $name
        $info = Render-Svg -SvgPath $iconSvg -Size $size -OutPath $out
        $bytes = (Get-Item -LiteralPath $out).Length
        Write-Host ('  ' + $name + '  ' + $info.Width + 'x' + $info.Height + '  ' + $bytes + ' bytes')
        $created++

        if ($icoSizes -contains $size) {
            $icoPaths.Add($out)
            $icoSizesFound.Add($size)
        }
    }

    $icoPath = Join-Path $iconDir 'mmmm.ico'
    Write-Ico -PngPaths $icoPaths.ToArray() -Sizes $icoSizesFound.ToArray() -OutPath $icoPath
    $icoBytes = (Get-Item -LiteralPath $icoPath).Length
    Write-Host ('  mmmm.ico  ' + ($icoSizesFound -join '/') + '  ' + $icoBytes + ' bytes')
    $created++

    $inset = $InsetPercent / 100.0

    $fgOut   = Join-Path $iconDir ('android-foreground-' + $adaptive + '.png')
    $fgInfo  = Render-Svg -SvgPath $iconSvg -Size $adaptive -OutPath $fgOut -Inset $inset
    $fgBytes = (Get-Item -LiteralPath $fgOut).Length
    Write-Host ('  android-foreground-' + $adaptive + '.png  ' + $fgInfo.Width + 'x' + $fgInfo.Height +
                '  ' + $fgBytes + ' bytes  inset ' + $InsetPercent + '%')
    $created++

    $monoOut   = Join-Path $iconDir ('android-monochrome-' + $adaptive + '.png')
    $monoInfo  = Render-Svg -SvgPath $monoSvg -Size $adaptive -OutPath $monoOut -Inset $inset
    $monoBytes = (Get-Item -LiteralPath $monoOut).Length
    Write-Host ('  android-monochrome-' + $adaptive + '.png  ' + $monoInfo.Width + 'x' + $monoInfo.Height +
                '  ' + $monoBytes + ' bytes  inset ' + $InsetPercent + '%')
    $created++

    Write-Host '------------------------------------------------------------------'
    Write-Host ('done: ' + $created + ' files in assets\icon, renderer ' + (Split-Path -Leaf $script:activeBrowser))
    exit 0
}
catch {
    Write-Host ('[ERROR] ' + $_.Exception.Message)
    Write-Host 'Nothing was silently skipped: the failing file is named above.'
    exit 1
}
finally {
    if (Test-Path -LiteralPath $workDir) {
        Remove-Item -LiteralPath $workDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}