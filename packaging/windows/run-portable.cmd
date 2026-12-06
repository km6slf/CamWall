@echo off
title CamWall camera server
rem Portable CamWall: keeps the server running (restarts it within seconds if it stops) and opens the wall once.
rem Close this window to stop CamWall. On first start Windows may ask whether CamWall may use private networks:
rem allow it so other devices on your LAN / mesh can connect.
cd /d "%~dp0"
set CAMWALL_ARGS=--open-browser
:loop
CamWall.exe %CAMWALL_ARGS%
if %errorlevel%==4 goto :eof
set CAMWALL_ARGS=
echo CamWall stopped - restarting in 3 seconds (close this window to quit)...
timeout /t 3 /nobreak >nul
goto loop
