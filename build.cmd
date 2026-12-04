@echo off
setlocal
rem ===========================================================================
rem  MMMM - build script (Windows)
rem
rem  Builds Core + Desktop. Android is built separately by
rem  tools\build-android.cmd, because it needs the Android SDK and a JDK,
rem  which not every machine has.
rem
rem  ASCII only: cmd prints bytes as OEM, so Cyrillic here turns into garbage.
rem ===========================================================================

set "ROOT=%~dp0"

echo.
echo  MMMM build
echo  ------------------------------------------------------------------

if not exist "%ROOT%MMMM.slnx" (
  echo [ERROR] MMMM.slnx not found. Run from the repo root.
  exit /b 1
)

where dotnet >nul 2>&1
if errorlevel 1 (
  echo [ERROR] dotnet SDK not found in PATH.
  echo         Install .NET SDK 10: https://dotnet.microsoft.com/download
  exit /b 1
)

rem A running exe holds the file and the build fails with CS0016.
tasklist /fi "imagename eq MMMM.exe" 2>nul | find /i "MMMM.exe" >nul
if not errorlevel 1 (
  echo [1/2] MMMM.exe is running - stopping it
  taskkill /im MMMM.exe /f >nul 2>&1
  ping -n 2 127.0.0.1 >nul
)

if not exist "%ROOT%assets\icon\mmmm.ico" (
  echo [note] assets\icon\mmmm.ico missing - generating icons...
  powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%tools\make-icons.ps1"
  if errorlevel 1 (
    echo [WARN] icon generation failed. The build continues without an icon,
    echo        but the exe and the window will show the default one.
  )
)

echo [1/2] compiling...
pushd "%ROOT%"
dotnet build MMMM.slnx -c Debug -v minimal --nologo
set "RC=%ERRORLEVEL%"
popd

if not "%RC%"=="0" (
  echo.
  echo [ERROR] build failed.
  exit /b 1
)

echo [2/2] done
echo.
echo    exe      : %ROOT%bin\MMMM.Desktop\net10.0-windows\MMMM.exe
echo    selftest : "%ROOT%bin\MMMM.Desktop\net10.0-windows\MMMM.exe" --selftest
echo.
endlocal
exit /b 0