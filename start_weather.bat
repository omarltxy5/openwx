@echo off
title FSX Live Weather - Full Stack

:: Auto-elevate to admin
net session >nul 2>&1
if %errorLevel% neq 0 (
    echo Requesting Administrator privileges...
    powershell -Command "Start-Process '%~f0' -Verb RunAs"
    exit /b
)

echo ============================================
echo   FSX Live Weather - Starting All Services
echo ============================================
echo.

:: Run bridge from FSX Modules folder (where FSUIPC4.DLL lives)
set BRIDGE_DIR=D:\FSX\Modules

if not exist "%BRIDGE_DIR%\FSUIPCBridge.exe" (
    echo [ERROR] Bridge not found in %BRIDGE_DIR%
    pause
    exit /b 1
)

:: Start bridge in a new window
echo [1/2] Starting 32-bit FSUIPC bridge from Modules folder...
start "FSUIPC Bridge" cmd /c "cd /d %BRIDGE_DIR% && FSUIPCBridge.exe"

:: Wait for bridge to initialize and connect to FSUIPC
echo [2/2] Waiting 5s for bridge to initialize...
timeout /t 5 /nobreak >nul

:: Start Python driver with injection enabled
echo Starting 64-bit Python weather driver...
echo.
cd /d "%~dp0driver"
python weather_driver.py --inject

echo.
echo [exit] Weather driver stopped.
pause
