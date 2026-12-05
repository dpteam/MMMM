# ============================================================================
#  MMMM - local checks
#
#  What it verifies (and why each one exists):
#    1. Build of Core + Desktop with zero warnings-as-errors surprises.
#    2. Every bridge command in BridgeContract.Commands has a branch in
#       BridgeDispatcher and a wrapper in web/js/api.js. A missing branch is
#       a silently dead button - the most expensive kind of bug, because the
#       build stays green.
#    3. No BOM/encoding damage and no LF in .cmd files (cmd.exe needs CRLF).
#    4. Every UI asset referenced by index.html is embedded in the csproj.
#    5. No Cyrillic in .cmd files (cmd prints bytes as OEM, so it turns into
#       garbage in the console).
#
#  Output is ASCII only on purpose: Windows PowerShell prints this file with
#  the console code page, and Cyrillic would come out as mojibake.
#
#  Exit code: 0 = all green, 1 = something failed.
# ============================================================================

param(
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
$failed = 0
$passed = 0

function Ok([string]$name) {
    $script:passed++
    Write-Host ("  [ok]   " + $name)
}

function Fail([string]$name, [string]$why) {
    $script:failed++
    Write-Host ("  [FAIL] " + $name)
    if ($why) { Write-Host ("         " + $why) }
}

function Section([string]$name) {
    Write-Host ""
    Write-Host $name
}

Write-Host ""
Write-Host "MMMM checks"
Write-Host "------------------------------------------------------------------"

# ---------------------------------------------------------------- build
Section "build"

if ($SkipBuild) {
    Write-Host "  [skip] build (-SkipBuild)"
} else {
    # Ищем exe, а не хардкодим путь: TFM у Desktop — net10.0-windows10.0.17763.0,
    # и после смены TFM проверка молча падала («exe produced»), хотя сборка цела.
    $exe = Get-ChildItem (Join-Path $root 'bin\MMMM.Desktop') -Recurse -Filter 'MMMM.exe' -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\Debug\\' -and $_.FullName -notmatch '\\win-x64\\' } |
        Select-Object -First 1 -ExpandProperty FullName

    Push-Location $root
    $output = & dotnet build MMMM.slnx -c Debug -v quiet --nologo 2>&1
    $code = $LASTEXITCODE
    Pop-Location

    if ($code -ne 0) {
        Fail "dotnet build" ($output | Select-Object -Last 12 | Out-String)
    } else {
        Ok "dotnet build"

        $warnings = $output | Select-String -Pattern ': warning ' -SimpleMatch
        if ($warnings) {
            Fail "no warnings" ($warnings | Select-Object -First 5 | Out-String)
        } else {
            Ok "no warnings"
        }
    }

    if (Test-Path $exe) {
        Ok "exe produced"
    } else {
        Fail "exe produced" $exe
    }
}

# ---------------------------------------------------------------- bridge contract
Section "bridge contract"

$contractPath = Join-Path $root 'src\MMMM.Core\Ipc\BridgeContract.cs'
$dispatcherPath = Join-Path $root 'src\MMMM.Core\Ipc\BridgeDispatcher.cs'
$apiPath = Join-Path $root 'web\js\api.js'

if (-not (Test-Path $contractPath)) {
    Fail "BridgeContract.cs" "file not found"
} elseif (-not (Test-Path $dispatcherPath)) {
    Fail "BridgeDispatcher.cs" "file not found"
} elseif (-not (Test-Path $apiPath)) {
    Fail "web/js/api.js" "file not found"
} else {
    $contract = Get-Content $contractPath -Raw -Encoding UTF8
    $dispatcher = Get-Content $dispatcherPath -Raw -Encoding UTF8
    $api = Get-Content $apiPath -Raw -Encoding UTF8

    # Только класс Commands. В файле рядом лежат Events и ErrorCodes, и они
    # не обязаны иметь ветку в диспетчере: событие отправляется, а не
    # принимается, а код ошибки — это литерал, а не команда. Раньше проверка
    # брала все const string подряд и падала на "toast" и "timeout".
    $commandsBlock = ""
    $commandsMatch = [regex]::Match($contract, 'public\s+static\s+class\s+Commands\s*\{(?<body>[\s\S]*?)\n\s{8}\}')
    if ($commandsMatch.Success) {
        $commandsBlock = $commandsMatch.Groups['body'].Value
    } else {
        Fail "Commands class found" "could not locate 'public static class Commands' in BridgeContract.cs"
    }

    # const string X = "value";  — нужны и имя, и значение.
    # Диспетчер ссылается на имена (BridgeContract.Commands.AppInfo), а
    # api.js — на значения ("app.info"). Проверять надо ровно то, что есть.
    $matches = [regex]::Matches($commandsBlock, 'public\s+const\s+string\s+(?<name>\w+)\s*=\s*"(?<value>[^"]*)"')

    $missingDispatcher = @()
    $missingApi = @()

    foreach ($m in $matches) {
        $name = $m.Groups['name'].Value
        $value = $m.Groups['value'].Value

        # Пустое значение — заглушка Unknown, у неё ветки быть не может.
        if ([string]::IsNullOrWhiteSpace($value)) { continue }

        # Диспетчер обязан ссылаться на КОНСТАНТУ, а не на литерал:
        # литерал в switch разошёлся бы с контрактом при переименовании.
        if ($dispatcher.IndexOf('Commands.' + $name, [System.StringComparison]::Ordinal) -lt 0) {
            $missingDispatcher += ($name + ' (' + $value + ')')
        }

        # Команды, которые обрабатывает сама платформа, а не api.js:
        # player.setPlaying зовёт player.js напрямую.
        if ($value -eq 'player.setPlaying') { continue }

        if ($api.IndexOf($value, [System.StringComparison]::Ordinal) -lt 0) {
            $missingApi += $value
        }
    }

    if ($missingDispatcher.Count -eq 0) {
        Ok "every command has a dispatcher branch"
    } else {
        Fail "every command has a dispatcher branch" ("missing: " + ($missingDispatcher -join ', '))
    }

    if ($missingApi.Count -eq 0) {
        Ok "every command has an api.js wrapper"
    } else {
        Fail "every command has an api.js wrapper" ("missing: " + ($missingApi -join ', '))
    }
}

# ---------------------------------------------------------------- encodings
Section "encodings"

$cmdFiles = Get-ChildItem -Path $root -Filter '*.cmd' -Recurse -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj|publish)\\' }

foreach ($f in $cmdFiles) {
    $bytes = [System.IO.File]::ReadAllBytes($f.FullName)
    $text = [System.Text.Encoding]::ASCII.GetString($bytes)

    # CRLF required: cmd.exe mis-parses if/else blocks with bare LF.
    $lfOnly = ([regex]::Matches($text, "(?<!`r)`n")).Count
    if ($lfOnly -gt 0) {
        Fail ($f.Name + " uses LF") ("bare LF count: " + $lfOnly)
    } else {
        Ok ($f.Name + " is CRLF")
    }

    # ASCII only: Cyrillic in .cmd turns into garbage in the console.
    $nonAscii = $bytes | Where-Object { $_ -gt 127 }
    if ($nonAscii) {
        Fail ($f.Name + " has non-ASCII bytes") "build scripts must be Latin only"
    }
}

$psFiles = Get-ChildItem -Path (Join-Path $root 'tools') -Filter '*.ps1' -Recurse -File -ErrorAction SilentlyContinue

foreach ($f in $psFiles) {
    $bytes = [System.IO.File]::ReadAllBytes($f.FullName)

    # Windows PowerShell 5.1 reads -File without BOM as ANSI and breaks on
    # Cyrillic ("Unexpected token }"). BOM is mandatory.
    $hasBom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF

    if ($hasBom) {
        Ok ($f.Name + " has UTF-8 BOM")
    } else {
        Fail ($f.Name + " has no BOM") "PowerShell 5.1 will read it as ANSI"
    }
}

# ---------------------------------------------------------------- bridge params
Section "bridge params"

# Параметр с именем "id" (или "cmd") затирается служебным полем запроса:
# bridge.js собирает { cmd, id } и затем присваивает id свой номер. Любой
# параметр с таким именем молча превращался в "r17" — так сломались
# плейлисты и альбомы («0 треков», «Некорректный запрос»). Проверка ловит
# это на сборке, а не в проде.
$apiForParams = Join-Path $root 'web\js\api.js'

if (-not (Test-Path $apiForParams)) {
    Fail "api.js for reserved params" "file not found"
} else {
    $apiText = Get-Content $apiForParams -Raw -Encoding UTF8

    # Ищем вызовы вида { id: ... } и { ..., id: ... } — ключ в объекте параметров.
    $reserved = [regex]::Matches($apiText, '\{\s*(?:[^}]*?,\s*)?(?<key>id|cmd)\s*:')

    if ($reserved.Count -eq 0) {
        Ok "api.js has no reserved params"
    } else {
        $where = ($reserved | ForEach-Object { $_.Groups['key'].Value }) -join ', '
        Fail "api.js has no reserved params" ("found: " + $where + " — переименуйте в playlistId и т.п.")
    }
}

# ---------------------------------------------------------------- ui assets
Section "ui assets"

$indexPath = Join-Path $root 'web\index.html'
$desktopCsproj = Join-Path $root 'src\MMMM.Desktop\MMMM.Desktop.csproj'
$androidCsproj = Join-Path $root 'src\MMMM.Android\MMMM.Android.csproj'

if (-not (Test-Path $indexPath)) {
    Fail "web/index.html" "file not found"
} else {
    $index = Get-Content $indexPath -Raw -Encoding UTF8
    $refs = [regex]::Matches($index, '(?:src|href)="([^"]+\.(?:css|js))"')

    $desktop = ""
    if (Test-Path $desktopCsproj) { $desktop = Get-Content $desktopCsproj -Raw -Encoding UTF8 }

    $android = ""
    if (Test-Path $androidCsproj) { $android = Get-Content $androidCsproj -Raw -Encoding UTF8 }

    $badDesktop = @()
    $badAndroid = @()

    foreach ($r in $refs) {
        $rel = $r.Groups[1].Value.TrimStart('/')

        if ($desktop -and $desktop.IndexOf($rel.Replace('/', '\'), [System.StringComparison]::Ordinal) -lt 0) {
            $badDesktop += $rel
        }

        if ($android -and $android.IndexOf($rel.Replace('/', '\'), [System.StringComparison]::Ordinal) -lt 0) {
            $badAndroid += $rel
        }
    }

    if ($badDesktop.Count -eq 0) {
        Ok "desktop embeds every referenced asset"
    } else {
        Fail "desktop embeds every referenced asset" ("missing: " + ($badDesktop -join ', '))
    }

    if ($badAndroid.Count -eq 0) {
        Ok "android packs every referenced asset"
    } else {
        Fail "android packs every referenced asset" ("missing: " + ($badAndroid -join ', '))
    }

    # Desktop отдаёт ассеты не «по имени файла», а по таблице Map в
    # WebAssets.cs. Файл может быть встроен в сборку и при этом недоступен
    # странице: ровно так equalizer.js не загрузился, а проверка молчала.
    $webAssetsPath = Join-Path $root 'src\MMMM.Desktop\WebAssets.cs'
    if (Test-Path $webAssetsPath) {
        $map = Get-Content $webAssetsPath -Raw -Encoding UTF8
        $missingMap = @()

        foreach ($r in $refs) {
            $rel = '/' + $r.Groups[1].Value.TrimStart('/')
            if ($map.IndexOf('"' + $rel + '"', [System.StringComparison]::Ordinal) -lt 0) {
                $missingMap += $rel
            }
        }

        if ($missingMap.Count -eq 0) {
            Ok "desktop serves every referenced asset"
        } else {
            Fail "desktop serves every referenced asset" ("not in WebAssets.Map: " + ($missingMap -join ', '))
        }
    }
}

# ---------------------------------------------------------------- summary
Write-Host ""
Write-Host "------------------------------------------------------------------"
Write-Host ("passed: " + $passed + ", failed: " + $failed)

if ($failed -eq 0) {
    Write-Host "ALL GREEN"
    exit 0
}

Write-Host "FAILED"
exit 1