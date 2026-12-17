@echo off
rem Proverava podatke za probu. Prevuci fasciklu sa datotekama na ovu datoteku, ili: proveri-podatke.cmd D:\podaci
rem Ne treba instalacija, baza, internet, ni prava administratora.
if "%~1"=="" (
  echo Prevuci fasciklu sa podacima na ovu datoteku.
  pause
  exit /b 2
)
"%~dp0program\SmartGrid.Web.exe" --proveri-podatke "%~1"
set "ISHOD=%errorlevel%"
if "%~2"=="" pause
exit /b %ISHOD%
