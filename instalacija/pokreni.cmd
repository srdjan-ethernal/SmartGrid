@echo off
rem Proverava server, pa pokrece aplikaciju. Od tada se ona sama pokrece uz racunar.
setlocal
set "PROGRAM=%~dp0program\SmartGrid.Web.exe"
set "PODESAVANJA=%~dp0podesavanja\podesavanja.json"

fltmc >nul 2>&1
if errorlevel 1 (
  echo Pokreni ovu datoteku kao administrator.
  goto lose
)
"%PROGRAM%" --proveri-server --podesavanja "%PODESAVANJA%" || goto lose
echo.
"%PROGRAM%" --napravi-zadatak "%~dp0podesavanja\zadatak.xml" --podesavanja "%PODESAVANJA%" || goto lose
schtasks /create /tn "Smart Grid DMS" /xml "%~dp0podesavanja\zadatak.xml" /f || goto lose
schtasks /run /tn "Smart Grid DMS" || goto lose
"%PROGRAM%" --sacekaj-pocetak --podesavanja "%PODESAVANJA%" || goto lose
echo.
echo Ako je ovo prvo pokretanje, odmah otvori aplikaciju u pregledacu i napravi nalog administratora.
if "%~1"=="" pause
exit /b 0

:lose
echo.
echo Aplikacija nije pokrenuta.
if "%~1"=="" pause
exit /b 1
