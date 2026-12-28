@echo off
rem Installs Setplecs for the current user (no administrator). The execution policy is only relaxed for this process.
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-Setplecs.ps1" %*
echo.
pause
