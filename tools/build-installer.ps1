# build-installer.ps1 - build the Windows installer with Inno Setup.
#
# Why this script exists instead of a bare ISCC call:
#   * Inno Setup needs a flat payload folder; dotnet publish output is spread
#     over bin\...\Release\win-x64. We publish into dist\installer\payload
#     first, so the .iss has exactly one Source line.
#   * The version must come from the tag (CI) or from Directory.Build.props
#     (local build). Hardcoding it in the .iss means the installer says 0.1.2
#     forever.
#   * ISCC lives in different places on different machines. We search instead
#     of assuming Program Files.
#
# Encoding note: UTF-8 with BOM and CRLF. Windows PowerShell 5.1 reads a
# BOM-less file as ANSI and breaks on non-ASCII paths. All output is Latin:
# a Cyrillic string turns into garbage in a cp866 console.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1
#   powershell -ExecutionPolicy Bypass -File tools\build-installer.ps1 -Version 0.1.2

[CmdletBinding()]
param(
    [string]$Version,
    [string]$RepoRoot,
    [switch]$SkipPublish
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
}

Write-Host ""
Write-Host "MMMM installer"
Write-Host "------------------------------------------------------------------"

# --- version ---------------------------------------------------------------

if ([string]::IsNullOrWhiteSpace($Version)) {
    # Directory.Build.props: <Version>0.1.7-alpha</Version>.
    # Для установщика нужен числовой вид без суффикса: "0.1.2".
    $props = Join-Path $RepoRoot 'Directory.Build.props'
    $raw = Select-String -Path $props -Pattern '<Version>([^<]+)</Version>' |
           Select-Object -First 1

    if (-not $raw) {
        Write-Host "[ERROR] could not read <Version> from Directory.Build.props"
        exit 1
    }

    $Version = $raw.Matches[0].Groups[1].Value
}

# Отрезаем -alpha/-beta: в имени файла установщика суффикс выглядит
# случайным, а версия нужна для AppVersion.
$numeric = ($Version -split '-')[0]

Write-Host ("version : " + $Version + "  (numeric " + $numeric + ")")

# --- ISCC ------------------------------------------------------------------

$isccCandidates = @(
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe',
    (Join-Path $env:LOCALAPPDATA 'UniGetUI\Chocolatey\bin\ISCC.exe')
)

$iscc = $null
foreach ($candidate in $isccCandidates) {
    if (Test-Path -LiteralPath $candidate) { $iscc = $candidate; break }
}

if (-not $iscc) {
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}

if (-not $iscc) {
    Write-Host "[ERROR] Inno Setup 6 not found."
    Write-Host "        Install it: https://jrsoftware.org/isdl.php"
    Write-Host "        or: choco install innosetup"
    exit 1
}

Write-Host ("iscc    : " + $iscc)

# --- payload ---------------------------------------------------------------

$payload = Join-Path $RepoRoot 'dist\installer\payload'

if (-not $SkipPublish) {
    if (Test-Path -LiteralPath $payload) { Remove-Item -LiteralPath $payload -Recurse -Force }

    Write-Host "publishing payload..."

    $proj = Join-Path $RepoRoot 'src\MMMM.Desktop\MMMM.Desktop.csproj'

    & dotnet publish $proj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:DebugType=none `
        -p:Version=$Version `
        -v quiet --nologo `
        -o $payload

    if ($LASTEXITCODE -ne 0) {
        Write-Host "[ERROR] dotnet publish failed"
        exit 1
    }
}

$exe = Join-Path $payload 'MMMM.exe'
if (-not (Test-Path -LiteralPath $exe)) {
    Write-Host ("[ERROR] payload has no MMMM.exe: " + $payload)
    exit 1
}

# XML-доки не нужны в раздаче: это справка для IDE, а не для пользователя.
Get-ChildItem -LiteralPath $payload -Filter '*.xml' -File -ErrorAction SilentlyContinue |
    Remove-Item -Force

# Сопутствующие файлы рядом с exe: иконка, README, лицензия, notice.
$extras = @(
    @{ From = 'assets\icon\mmmm.ico';       To = 'mmmm.ico' },
    @{ From = 'README.md';                  To = 'README.md' },
    @{ From = 'LICENSE';                    To = 'LICENSE' },
    @{ From = 'docs\ALPHA-TESTING.md';      To = 'README-ALPHA.md' }
)

foreach ($item in $extras) {
    $src = Join-Path $RepoRoot $item.From
    if (Test-Path -LiteralPath $src) {
        Copy-Item -LiteralPath $src -Destination (Join-Path $payload $item.To) -Force
    }
}

$payloadSize = (Get-ChildItem -LiteralPath $payload -Recurse -File | Measure-Object Length -Sum).Sum
Write-Host ("payload : {0:N1} MB" -f ($payloadSize / 1MB))

# --- compile ---------------------------------------------------------------

$iss = Join-Path $RepoRoot 'installer\mmmm.iss'

Write-Host "compiling installer..."

& $iscc "/DAppVersion=$numeric" $iss

if ($LASTEXITCODE -ne 0) {
    Write-Host "[ERROR] ISCC failed"
    exit 1
}

$outDir = Join-Path $RepoRoot 'dist\installer'
$setup = Get-ChildItem -LiteralPath $outDir -Filter '*-setup.exe' -File |
         Sort-Object LastWriteTime -Descending |
         Select-Object -First 1

if (-not $setup) {
    Write-Host "[ERROR] installer was not produced"
    exit 1
}

$hash = (Get-FileHash -LiteralPath $setup.FullName -Algorithm SHA256).Hash.ToLower()

Write-Host ""
Write-Host "------------------------------------------------------------------"
Write-Host ("done    : " + $setup.FullName)
Write-Host ("size    : {0:N1} MB" -f ($setup.Length / 1MB))
Write-Host ("sha256  : " + $hash)
Write-Host ""
exit 0
