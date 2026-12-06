@echo off
setlocal enabledelayedexpansion

echo ========================================================
echo   BabilGemLN - Single-Click Portable Build Script
echo ========================================================
echo.

:: Ensure user-local dotnet SDK is discovered if present
if exist "%USERPROFILE%\.dotnet\dotnet.exe" (
    set "DOTNET_ROOT=%USERPROFILE%\.dotnet"
    set "PATH=%USERPROFILE%\.dotnet;!PATH!"
)

where dotnet >nul 2>nul
if %ERRORLEVEL% neq 0 (
    echo [ERROR] .NET SDK could not be located in PATH or %USERPROFILE%\.dotnet.
    echo Please install .NET 8.0 SDK or run dotnet-install.ps1.
    exit /b 1
)

echo [INFO] Using .NET SDK:
dotnet --version
if %ERRORLEVEL% neq 0 (
    echo [ERROR] Failed to query dotnet version.
    exit /b %ERRORLEVEL%
)

echo.
echo [1/3] Restoring dependencies...
dotnet restore "%~dp0BabilDoc.sln"
if %ERRORLEVEL% neq 0 (
    echo [ERROR] Restore failed with exit code %ERRORLEVEL%.
    exit /b %ERRORLEVEL%
)

echo.
echo [2/3] Building solution in Release mode...
dotnet build "%~dp0BabilDoc.sln" -c Release --no-restore
if %ERRORLEVEL% neq 0 (
    echo [ERROR] Build failed with exit code %ERRORLEVEL%.
    exit /b %ERRORLEVEL%
)

echo.
echo [3/3] Publishing standalone single-file win-x64 distribution...
if exist "%~dp0src\BabilDoc.App\BabilDoc.App.csproj" (
    dotnet publish "%~dp0src\BabilDoc.App\BabilDoc.App.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o "%~dp0dist\BabilGemLN"
) else (
    dotnet publish "%~dp0src\BabilDoc.Infrastructure\BabilDoc.Infrastructure.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o "%~dp0dist\BabilGemLN"
)
if %ERRORLEVEL% neq 0 (
    echo [ERROR] Publish failed with exit code %ERRORLEVEL%.
    exit /b %ERRORLEVEL%
)

echo.
echo ========================================================
echo   Build and Publish Succeeded!
echo   Target: %~dp0dist\BabilGemLN
echo ========================================================
exit /b 0
