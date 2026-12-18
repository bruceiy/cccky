@echo off
rem Builds dist\<product name>.exe. See build.ps1 for the real work.
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1"
