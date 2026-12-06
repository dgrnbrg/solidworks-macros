@echo off
setlocal
set "SCRIPT_DIR=%~dp0scripts"
if /i "%~1"=="--inspect" (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%\Sync-BookcaseAspireGraphics.ps1" -InspectOnly
) else (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%SCRIPT_DIR%\Sync-BookcaseAspireGraphics.ps1" %*
)
if errorlevel 1 (
    echo.
    echo [ERROR] Aspire Graphics Sync failed. See details above.
    pause
    exit /b 1
)
echo.
echo [DONE] Press any key to close...
pause >nul
