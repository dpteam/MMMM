@echo off
setlocal
rem ===========================================================================
rem  MMMM - publish script (Windows)
rem
rem  Self-contained single-file: the user does NOT need .NET installed.
rem
rem    build.cmd   - fast dev build (needs .NET 10 SDK on the machine)
rem    publish.cmd - ready-to-ship folder (runtime bundled inside)
rem
rem  ASCII only: cmd prints bytes as OEM.
rem ===========================================================================

set "ROOT=%~dp0"
set "OUT=%ROOT%publish"

echo.
echo  MMMM publish - self-contained, single-file
echo  ------------------------------------------------------------------

if not exist "%ROOT%MMMM.slnx" (
  echo [ERROR] MMMM.slnx not found. Run from the repo root.
  exit /b 1
)

where dotnet >nul 2>&1
if errorlevel 1 (
  echo [ERROR] dotnet SDK not found in PATH.
  exit /b 1
)

tasklist /fi "imagename eq MMMM.exe" 2>nul | find /i "MMMM.exe" >nul
if not errorlevel 1 (
  echo [1/3] MMMM.exe is running - stopping it
  taskkill /im MMMM.exe /f >nul 2>&1
  ping -n 2 127.0.0.1 >nul
)

if not exist "%ROOT%assets\icon\mmmm.ico" (
  echo [1/3] generating icons...
  powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%tools\make-icons.ps1"
  if errorlevel 1 (
    echo [WARN] icon generation failed, publishing without an icon.
  )
)

if exist "%OUT%" rmdir /s /q "%OUT%"

echo [2/3] publishing - takes up to a minute...
pushd "%ROOT%"
dotnet publish src\MMMM.Desktop\MMMM.Desktop.csproj -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true ^
  -p:EnableCompressionInSingleFile=true ^
  -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:DebugType=none ^
  -v minimal --nologo ^
  -o "%OUT%"
set "RC=%ERRORLEVEL%"
popd

if not "%RC%"=="0" (
  echo.
  echo [ERROR] publish failed.
  exit /b 1
)

echo [3/3] laying out assets...
if exist "%ROOT%assets\icon\mmmm.ico" copy /y "%ROOT%assets\icon\mmmm.ico" "%OUT%\" >nul
if exist "%ROOT%README.md" copy /y "%ROOT%README.md" "%OUT%\" >nul
if exist "%ROOT%LICENSE" copy /y "%ROOT%LICENSE" "%OUT%\" >nul

if not exist "%OUT%\MMMM.exe" (
  echo [ERROR] %OUT%\MMMM.exe was not produced.
  exit /b 1
)

for %%F in ("%OUT%\MMMM.exe") do set "SIZE=%%~zF"
set /a SIZE_MB=%SIZE% / 1048576

echo.
echo  Done.
echo    folder  : %OUT%
echo    exe     : %OUT%\MMMM.exe  - %SIZE_MB% MB
echo    .NET    : not required - bundled in the exe
echo    selftest: "%OUT%\MMMM.exe" --selftest
echo.
endlocal
exit /b 0