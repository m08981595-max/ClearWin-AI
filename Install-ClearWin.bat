@echo off
:: ClearWin v2.7.7 Installer - Self-elevating batch wrapper
:: Run this file directly (double-click or from cmd) - it will auto-elevate

title ClearWin v2.7.7 Installer
cd /d "%~dp0"

:: Check for admin rights
net session >nul 2>&1
if %errorLevel% neq 0 (
    echo Requesting Administrator privileges...
    powershell -Command "Start-Process '%~f0' -Verb RunAs -Wait"
    exit /b
)

echo.
echo ============================================
echo  ClearWin v2.7.7 - Windows Optimization
echo  AI Execution Center - Installer
echo ============================================
echo.

powershell -NoProfile -ExecutionPolicy Bypass -File "Install-ClearWin.ps1"

:: SECURITY-FIX N-04 (REVIEW_V2_SECURITY.md): belt-and-braces tweak integrity
:: manifest step. Install-ClearWin.ps1 already generates it after copying files;
:: this guarantees the catalog exists even on re-runs / partial installs.
if exist "%ProgramFiles%\ClearWin\Resources\tweaks" (
    if exist "%~dp0tools\Generate-TweakManifest.ps1" (
        echo Generating tweak integrity manifest...
        powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\Generate-TweakManifest.ps1" -TweaksRoot "%ProgramFiles%\ClearWin\Resources\tweaks"
    ) else (
        echo WARNING: tools\Generate-TweakManifest.ps1 not found - install has NO tweak integrity catalog.
    )
)

echo.
echo Installation complete. Press any key to exit...
pause >nul