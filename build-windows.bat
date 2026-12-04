@echo off
rem Builds the Windows release of YARG with LAN multiplayer.
rem Requirements: Git + Git LFS, Unity Hub with Unity 6000.3.5f2 (signed in with a Personal license).
rem Optional: .NET SDK (restores NuGet packages before Unity opens).
rem If Unity is installed elsewhere: set UNITY_EXE=C:\path\to\Unity.exe before running.
setlocal
chcp 65001 >nul
cd /d "%~dp0"

set "UNITY_VERSION=6000.3.5f2"
if not defined UNITY_EXE set "UNITY_EXE=%ProgramFiles%\Unity\Hub\Editor\%UNITY_VERSION%\Editor\Unity.exe"
set "OUT_DIR=%~dp0Build\YARG-LAN"
set "LOG=%~dp0build.log"

echo ==== YARG LAN - Windows build ====
echo.

if not exist ".git" (
    echo [ERROR] This folder is not a git clone. Download it with:
    echo         git clone -b lan-multiplayer --recursive https://github.com/Gustavo-lu/YARG-Lan-Multiplayer.git
    goto :fail
)
where git >nul 2>nul || (echo [ERROR] Git not found: https://git-scm.com/downloads & goto :fail)
git lfs version >nul 2>nul || (echo [ERROR] Git LFS not found: https://git-lfs.com & goto :fail)
if not exist "%UNITY_EXE%" (
    echo [ERROR] Unity %UNITY_VERSION% not found at:
    echo         %UNITY_EXE%
    echo         Install it via Unity Hub or set UNITY_EXE to the path of Unity.exe.
    goto :fail
)

echo [1/4] Pulling assets ^(Git LFS^)...
git lfs install >nul
git lfs pull || goto :fail

echo [2/4] Updating YARG.Core submodule...
git submodule update --init --recursive || goto :fail

echo [3/4] Restoring NuGet packages...
where dotnet >nul 2>nul
if errorlevel 1 (
    echo [WARN] .NET SDK not found, Unity will try to restore packages on its own.
) else (
    dotnet tool install --global NuGetForUnity.Cli >nul 2>nul
    "%USERPROFILE%\.dotnet\tools\nugetforunity.exe" restore || echo [WARN] NuGet restore failed, Unity will try on its own.
)

echo [4/4] Building in Unity. First-time import of the whole project can take over an hour.
echo       Follow progress in: %LOG%
"%UNITY_EXE%" -batchmode -quit -projectPath "%~dp0." -buildTarget Win64 -executeMethod Editor.Build.CommandLineBuild.BuildWindows -output "%OUT_DIR%\YARG.exe" -logFile "%LOG%"
if errorlevel 1 goto :fail

echo Zipping build...
powershell -NoProfile -Command "Compress-Archive -Path '%OUT_DIR%\*' -DestinationPath '%OUT_DIR%.zip' -Force"

echo.
echo ==== Done! ====
echo Game:  %OUT_DIR%\YARG.exe
echo Zip:   %OUT_DIR%.zip
echo In-game: Main Menu ^> LAN
pause
exit /b 0

:fail
echo.
echo ==== Build failed ====
if exist "%LOG%" (
    echo Last lines of %LOG%:
    powershell -NoProfile -Command "Get-Content -Tail 40 '%LOG%'"
)
pause
exit /b 1
