@echo off
setlocal EnableExtensions EnableDelayedExpansion
title BabilGemLN (Portable)

set "ROOT_DIR=%~dp0"
if "%ROOT_DIR:~-1%"=="\" set "ROOT_DIR=%ROOT_DIR:~0,-1%"
set "DIST_DIR=%ROOT_DIR%\dist\BabilGemLN"
set "APP_EXE=%DIST_DIR%\BabilGemLN.exe"
set "LEGACY_DIR=%ROOT_DIR%\dist\BabilDocStudio"

:: Strict portable sandbox isolation (Zero AppData / system Temp leakage)
set "SANDBOX_ROOT=%DIST_DIR%"
if not exist "%SANDBOX_ROOT%" mkdir "%SANDBOX_ROOT%"

:: Preserve user runtimes/models/config if migrating from legacy dist\BabilDocStudio
if exist "%LEGACY_DIR%" (
    for %%D in (runtime models config projects) do (
        if exist "%LEGACY_DIR%\%%D" if not exist "%SANDBOX_ROOT%\%%D" (
            xcopy /E /I /Q /Y "%LEGACY_DIR%\%%D" "%SANDBOX_ROOT%\%%D" >nul 2>nul
        )
    )
)

if not exist "%SANDBOX_ROOT%\data\appdata" mkdir "%SANDBOX_ROOT%\data\appdata"
if not exist "%SANDBOX_ROOT%\data\localappdata" mkdir "%SANDBOX_ROOT%\data\localappdata"
if not exist "%SANDBOX_ROOT%\cache\temp" mkdir "%SANDBOX_ROOT%\cache\temp"
if not exist "%SANDBOX_ROOT%\cache\npm" mkdir "%SANDBOX_ROOT%\cache\npm"
if not exist "%SANDBOX_ROOT%\cache\huggingface" mkdir "%SANDBOX_ROOT%\cache\huggingface"

set "APPDATA=%SANDBOX_ROOT%\data\appdata"
set "LOCALAPPDATA=%SANDBOX_ROOT%\data\localappdata"
set "TEMP=%SANDBOX_ROOT%\cache\temp"
set "TMP=%SANDBOX_ROOT%\cache\temp"
set "HF_HOME=%SANDBOX_ROOT%\cache\huggingface"
set "XDG_CACHE_HOME=%SANDBOX_ROOT%\cache"
set "NPM_CONFIG_CACHE=%SANDBOX_ROOT%\cache\npm"
set "PUPPETEER_SKIP_DOWNLOAD=1"

set "FORCE_REBUILD=0"
if /I "%~1"=="--rebuild" set "FORCE_REBUILD=1"

if "%FORCE_REBUILD%"=="0" if exist "%APP_EXE%" (
    start "" "%APP_EXE%"
    exit /b 0
)

echo =====================================================================
echo           BabilGemLN - Portable Build ^& First-Run Launcher
echo =====================================================================
echo.

if exist "%USERPROFILE%\.dotnet\dotnet.exe" (
    set "DOTNET_ROOT=%USERPROFILE%\.dotnet"
    set "PATH=%USERPROFILE%\.dotnet;!PATH!"
)

where dotnet >nul 2>nul
if %ERRORLEVEL% neq 0 (
    echo [ERROR] .NET SDK not found in PATH. Install .NET 8/10 SDK or run build.bat.
    pause
    exit /b 1
)

echo [1/2] Building and publishing portable win-x64 BabilGemLN...
dotnet publish "%ROOT_DIR%\src\BabilDoc.App\BabilDoc.App.csproj" -c Release -r win-x64 --self-contained true -o "%DIST_DIR%"
if %ERRORLEVEL% neq 0 (
    echo [ERROR] Build/publish failed with exit code %ERRORLEVEL%.
    pause
    exit /b %ERRORLEVEL%
)

if not exist "%APP_EXE%" (
    echo [ERROR] Expected binary not found at "%APP_EXE%".
    pause
    exit /b 1
)

echo [2/2] Launching BabilGemLN (Portable)...
start "" "%APP_EXE%"
exit /b 0
