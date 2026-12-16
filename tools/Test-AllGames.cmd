@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\Test-GameCompatibility.ps1" -RenderCheck
pause
