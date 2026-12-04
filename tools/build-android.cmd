@echo off
setlocal
rem ===========================================================================
rem  MMMM - Android APK build
rem
rem  Requires: dotnet workload install android, Android SDK, JDK 17+.
rem  The SDK path comes from ANDROID_HOME, or from C:\Android\sdk by default.
rem
rem  ASCII only.
rem ===========================================================================

set "ROOT=%~dp0.."

echo.
echo  MMMM Android build
echo  ------------------------------------------------------------------

if "%ANDROID_HOME%"=="" (
  if exist "C:\Android\sdk" (
    set "ANDROID_HOME=C:\Android\sdk"
  ) else (
    echo [ERROR] Android SDK not found.
    echo         Set ANDROID_HOME or install command-line tools to C:\Android\sdk
    exit /b 1
  )
)

echo  SDK: %ANDROID_HOME%

if not exist "%ROOT%assets\icon\android-foreground-432.png" (
  echo  [note] android icons missing - generating...
  powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%tools\make-icons.ps1"
  if errorlevel 1 exit /b 1
)

echo  scaling mipmap set...
powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%tools\android-icons.ps1"
if errorlevel 1 (
  echo [ERROR] android icon scaling failed.
  exit /b 1
)

pushd "%ROOT%src\MMMM.Android"
dotnet build -c Release -p:AndroidSdkDirectory="%ANDROID_HOME%" -v minimal --nologo
set "RC=%ERRORLEVEL%"
popd

if not "%RC%"=="0" (
  echo.
  echo [ERROR] Android build failed.
  exit /b 1
)

echo.
echo  Done.
echo    APK: %ROOT%src\MMMM.Android\bin\Release\net10.0-android\xyz.dartpower.mmmm-Signed.apk
echo    Install: adb install -r "%ROOT%src\MMMM.Android\bin\Release\net10.0-android\xyz.dartpower.mmmm-Signed.apk"
echo.
endlocal
exit /b 0