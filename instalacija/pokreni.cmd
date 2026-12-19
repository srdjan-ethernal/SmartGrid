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
rem Zadatak se ranije zvao "Smart Grid DMS"; posle nadogradnje ostaje samo novi.
schtasks /query /tn "Smart Grid DMS" >nul 2>&1 && schtasks /delete /tn "Smart Grid DMS" /f >nul
schtasks /create /tn "Ethernal Smart Grid" /xml "%~dp0podesavanja\zadatak.xml" /f || goto lose
schtasks /run /tn "Ethernal Smart Grid" || goto lose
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
