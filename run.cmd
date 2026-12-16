@echo off
rem Alive launcher for cmd.exe: forwards to run.ps1 (PowerShell 7 if installed, else Windows PowerShell).
where pwsh >nul 2>nul && (pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0run.ps1" %* & exit /b %errorlevel%)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run.ps1" %*
