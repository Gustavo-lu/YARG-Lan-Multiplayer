@echo off
rem Gera a build Windows do YARG com multiplayer LAN.
rem Requisitos: Git + Git LFS, Unity Hub com o Unity 6000.3.5f2 (logado com licenca Personal).
rem Opcional: .NET SDK (restaura os pacotes NuGet antes de abrir o Unity).
rem Se o Unity estiver em outro lugar: set UNITY_EXE=C:\caminho\Unity.exe  antes de rodar.
setlocal
chcp 65001 >nul
cd /d "%~dp0"

set "UNITY_VERSION=6000.3.5f2"
if not defined UNITY_EXE set "UNITY_EXE=%ProgramFiles%\Unity\Hub\Editor\%UNITY_VERSION%\Editor\Unity.exe"
set "OUT_DIR=%~dp0Build\YARG-LAN"
set "LOG=%~dp0build.log"

echo ==== YARG LAN - build Windows ====
echo.

if not exist ".git" (
    echo [ERRO] Esta pasta nao e um clone git. Baixe com:
    echo        git clone -b lan-multiplayer --recursive https://github.com/Gustavo-lu/YARG.git
    goto :fail
)
where git >nul 2>nul || (echo [ERRO] Git nao encontrado: https://git-scm.com/downloads & goto :fail)
git lfs version >nul 2>nul || (echo [ERRO] Git LFS nao encontrado: https://git-lfs.com & goto :fail)
if not exist "%UNITY_EXE%" (
    echo [ERRO] Unity %UNITY_VERSION% nao encontrado em:
    echo        %UNITY_EXE%
    echo        Instale pelo Unity Hub ou defina UNITY_EXE com o caminho do Unity.exe.
    goto :fail
)

echo [1/4] Baixando assets ^(Git LFS^)...
git lfs install >nul
git lfs pull || goto :fail

echo [2/4] Atualizando submodulo YARG.Core...
git submodule update --init --recursive || goto :fail

echo [3/4] Restaurando pacotes NuGet...
where dotnet >nul 2>nul
if errorlevel 1 (
    echo [AVISO] .NET SDK nao encontrado, o Unity vai tentar restaurar os pacotes sozinho.
) else (
    dotnet tool install --global NuGetForUnity.Cli >nul 2>nul
    "%USERPROFILE%\.dotnet\tools\nugetforunity.exe" restore || echo [AVISO] Restore do NuGet falhou, o Unity vai tentar sozinho.
)

echo [4/4] Compilando no Unity. Na primeira vez ele importa o projeto inteiro e pode levar mais de 1 hora.
echo       Acompanhe o log em: %LOG%
"%UNITY_EXE%" -batchmode -quit -projectPath "%~dp0." -buildTarget Win64 -executeMethod Editor.Build.CommandLineBuild.BuildWindows -output "%OUT_DIR%\YARG.exe" -logFile "%LOG%"
if errorlevel 1 goto :fail

echo Compactando...
powershell -NoProfile -Command "Compress-Archive -Path '%OUT_DIR%\*' -DestinationPath '%OUT_DIR%.zip' -Force"

echo.
echo ==== Pronto! ====
echo Jogo:  %OUT_DIR%\YARG.exe
echo Zip:   %OUT_DIR%.zip
echo No jogo: Configuracoes ^> Experimental ^> Multiplayer LAN
pause
exit /b 0

:fail
echo.
echo ==== A build falhou ====
if exist "%LOG%" (
    echo Ultimas linhas de %LOG%:
    powershell -NoProfile -Command "Get-Content -Tail 40 '%LOG%'"
)
pause
exit /b 1
