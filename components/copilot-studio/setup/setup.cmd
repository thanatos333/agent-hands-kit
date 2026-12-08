@echo off
rem PC Bridge setup (Agent Hands Kit - Copilot Studio). Double-click to install / update.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0setup.ps1" %*
pause
