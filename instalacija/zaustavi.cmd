@echo off
rem Uredno zaustavlja aplikaciju. Posle toga se ne pokrece sama dok se ne pokrene pokreni.cmd.
setlocal

fltmc >nul 2>&1
if errorlevel 1 (
  echo Pokreni ovu datoteku kao administrator.
  goto lose
)
rem Zadatak bi je inace posle jednog minuta ponovo pokrenuo.
schtasks /query /tn "Ethernal Smart Grid" >nul 2>&1 && schtasks /change /tn "Ethernal Smart Grid" /disable
schtasks /query /tn "Smart Grid DMS" >nul 2>&1 && schtasks /change /tn "Smart Grid DMS" /disable
"%~dp0program\SmartGrid.Web.exe" --zaustavi --podesavanja "%~dp0podesavanja\podesavanja.json" || goto lose
if "%~1"=="" pause
exit /b 0

:lose
echo.
echo Aplikacija nije zaustavljena.
if "%~1"=="" pause
exit /b 1
