@echo off
setlocal
set SRC=D:\bili_tmp\MirrorBoost\bin\MirrorBoost.dll
set DST=D:\sifu\BepInEx\plugins\Lethe\mods\MirrorBoost\MirrorBoost.dll
set WEBSRC=D:\bili_tmp\MirrorBoost\web\index.html
set WEBDST=D:\sifu\BepInEx\plugins\Lethe\mods\MirrorBoost\web\index.html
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
if exist "%WEBSRC%" (
  if not exist "D:\sifu\BepInEx\plugins\Lethe\mods\MirrorBoost\web" mkdir "D:\sifu\BepInEx\plugins\Lethe\mods\MirrorBoost\web" >nul 2>nul
  copy /y "%WEBSRC%" "%WEBDST%" >nul
  if errorlevel 1 (
    echo [MirrorBoost] Web deploy failed.
    pause
    exit /b 1
  )
  echo [MirrorBoost] Web deployed.
)
echo [MirrorBoost] Deployed OK. Relaunch the game to take effect.
pause
