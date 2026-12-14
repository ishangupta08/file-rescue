@echo off
rem Opens File Rescue. Works offline - uses only what is built into Windows.
start "" powershell.exe -NoProfile -ExecutionPolicy Bypass -STA -WindowStyle Hidden -File "%~dp0FileRescue.ps1"
