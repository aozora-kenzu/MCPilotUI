@echo off
setlocal EnableExtensions

cd /d "%~dp0"

where dotnet >nul 2>&1
if errorlevel 1 (
    echo [ERROR] .NET 10 SDK ^(dotnet^) was not found in PATH.
    echo Install .NET 10 SDK from https://dotnet.microsoft.com/download
    goto fail
)

set "PUBLISH_ARGS=-SelfContained"
set "RUN_TESTS=1"

:parse_args
if "%~1"=="" goto done_args
if /I "%~1"=="--fd" set "PUBLISH_ARGS="
if /I "%~1"=="--framework-dependent" set "PUBLISH_ARGS="
if /I "%~1"=="--self-contained" set "PUBLISH_ARGS=-SelfContained"
if /I "%~1"=="--no-test" set "RUN_TESTS=0"
shift
goto parse_args
:done_args

echo ========================================================
echo  MCPilotUI - Portable Build ^& Publish Script
echo ========================================================
echo.

if "%RUN_TESTS%"=="1" (
    echo [1/2] Running unit tests ^(Release^)...
    dotnet test MCPilotUI.sln -c Release --nologo
    if errorlevel 1 (
        echo.
        echo [ERROR] Unit tests failed. Build aborted.
        goto fail
    )
    echo.
    echo [2/2] Publishing portable single-file executable...
) else (
    echo [1/1] Publishing portable single-file executable ^(tests skipped^)...
)

set "PS_EXE=powershell"
where pwsh >nul 2>&1
if not errorlevel 1 set "PS_EXE=pwsh"

%PS_EXE% -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\publish.ps1" %PUBLISH_ARGS%
if errorlevel 1 (
    echo.
    echo [ERROR] Publish failed.
    goto fail
)

echo.
echo [OK] Build complete! Output: %~dp0dist\win-x64\MCPilotUI.exe
echo.
goto end

:fail
set "EXIT_CODE=1"
goto maybe_pause

:end
set "EXIT_CODE=0"

:maybe_pause
setlocal EnableDelayedExpansion
echo !CMDCMDLINE! | find /I "/c" >nul
if not errorlevel 1 (
    echo !CMDCMDLINE! | find /I "%~nx0" >nul
    if not errorlevel 1 (
        echo !CMDCMDLINE! | find /I "&&" >nul
        if errorlevel 1 pause
    )
)
endlocal
exit /b %EXIT_CODE%
