# Проверки и сборка

## `tools\check.ps1`

Локальный CI. Запускать перед коммитом:

```bat
powershell -NoProfile -ExecutionPolicy Bypass -File tools\check.ps1
```

Что проверяет и **почему именно это**:

| Проверка | Зачем |
|---|---|
| `dotnet build` без ошибок | банально, но нужно |
| **нет предупреждений** | предупреждение — это будущая ошибка; в проекте их ноль, и держать ноль дешевле, чем разбирать 200 |
| exe действительно появился | «сборка прошла» и «файл есть» — разные вещи |
| **каждая команда моста имеет ветку в диспетчере** | пропущенная ветка = молча неработающая кнопка при зелёной сборке |
| **каждая команда моста есть в `web/js/api.js`** | то же, но со стороны UI |
| `.cmd` в CRLF | cmd.exe ломает разбор `if/else` на голом LF |
| `.cmd` только латиница | cmd печатает байты как OEM, кириллица превращается в мусор |
| `.ps1` с UTF-8 BOM | PowerShell 5.1 читает файл без BOM как ANSI и падает на кириллице |
| **все ресурсы из `index.html` вшиты в csproj** | иначе UI в exe открывается пустым, а APK — без стилей |

Флаг `-SkipBuild` пропускает сборку (полезно в CI, где она уже была).

Код возврата: `0` — всё зелёное, `1` — есть провалы. CI смотрит только на него.

## `tools\make-icons.ps1`

Генерирует PNG и ICO из `assets\icon.svg` через headless Edge/Chrome.

```bat
powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-icons.ps1
```

Результат — `assets\icon\`:

| Файл | Назначение |
|---|---|
| `mmmm-16.png` … `mmmm-512.png` | иконки для README и документов |
| `mmmm.ico` | иконка exe и окна (16/32/48/64/128/256 внутри) |
| `android-foreground-432.png` | foreground для adaptive icon |
| `android-monochrome-432.png` | monochrome-слой (Android 13+) |

Скрипт идемпотентный. Если Edge/Chrome не найден — печатает внятную
ошибку и выходит с кодом 1, а не делает вид, что сработало.

## `build.cmd`

Быстрая сборка Core + Desktop для разработки. Требует .NET SDK 10.

## `publish.cmd`

То, что отдаётся людям: self-contained single-file, .NET внутри, ~60 МБ.
Результат — `publish\MMMM.exe`.

## `tools\build-android.cmd`

APK. Требует Android SDK (`C:\Android\sdk` или `ANDROID_HOME`) и JDK 17+.

Результат — `src\MMMM.Android\bin\Release\net10.0-android\xyz.dartpower.mmmm-Signed.apk`.

## CI

`.github\workflows\build.yml` делает три вещи:

1. **windows** — сборка с `-warnaserror`, иконки, `--selftest`, проверки
   контракта. Красный здесь = релиза нет.
2. **android** — APK отдельной работой: нужен SDK и JDK, и падение Android
   не должно блокировать Windows-релиз (и наоборот).
3. **release** — по тегу `v*`: публикация с версией **из тега**, а не из
   csproj. Иначе exe рапортует старую версию и самообновление зацикливается.
