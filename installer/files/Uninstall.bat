@echo off
title SP2 Terrain Diffusion - uninstall
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1" -Uninstall %*
echo.
pause
