@echo off
rem Clova Desk emulator manager (GUI), see ui.ps1
start "" powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -WindowStyle Hidden -File "%~dp0src\manager\ui.ps1"
