@echo off
setlocal
title WAR - Portable Tinydroid Runtime Setup
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0install_runtime.ps1"
echo.
pause
