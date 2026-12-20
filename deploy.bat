@echo off
setlocal
set SRC=D:\bili_tmp\MirrorBoost\bin\MirrorBoost.dll
set DST=D:\sifu\BepInEx\plugins\Lethe\mods\MirrorBoost\MirrorBoost.dll
tasklist /FI "IMAGENAME eq LimbusCompany.exe" 2>nul | find /I "LimbusCompany.exe" >nul
if not errorlevel 1 (
  echo [MirrorBoost] LimbusCompany is still running. Close the game first.
  pause
  exit /b 1
)
copy /y "%SRC%" "%DST%" >nul
if errorlevel 1 (
  echo [MirrorBoost] Deploy failed.
  pause
  exit /b 1
)
echo [MirrorBoost] Deployed OK. Relaunch the game to take effect.
pause
