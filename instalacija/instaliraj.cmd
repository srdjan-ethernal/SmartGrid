@echo off
rem Samo slova bez kvacica: Windows drugacije ume da preskoci deo datoteke.
rem Prva instalacija. Upotreba: instaliraj.cmd [fascikla], bez fascikle C:\SmartGridDms
setlocal
set "KOREN=%~1"
if "%KOREN%"=="" set "KOREN=C:\SmartGridDms"

fltmc >nul 2>&1
if errorlevel 1 (
  echo Pokreni ovu datoteku kao administrator.
  goto lose
)
if exist "%KOREN%\program\SmartGrid.Web.exe" (
  echo Aplikacija vec postoji u %KOREN%. Za novu verziju pokreni azuriraj.cmd.
  goto lose
)
rem Prava na fascikli se menjaju, pa ne sme da bude neka koja se vec koristi.
dir /b /a "%KOREN%" 2>nul | findstr "^" >nul
if not errorlevel 1 (
  echo Fascikla %KOREN% nije prazna. Navedi drugu: instaliraj.cmd D:\SmartGridDms
  goto lose
)

echo Pravim fascikle u %KOREN%
mkdir "%KOREN%\program" "%KOREN%\podesavanja" "%KOREN%\podaci" "%KOREN%\kopije" || goto lose
rem Administratori i sistem imaju sva prava, a nalog pod kojim aplikacija radi (NETWORK SERVICE) samo cita. Drugi korisnici nemaju pristup.
icacls "%KOREN%" /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "*S-1-5-20:(OI)(CI)RX" /q || goto lose
rem U podatke i kopije aplikacija i upisuje.
icacls "%KOREN%\podaci" /grant "*S-1-5-20:(OI)(CI)M" /q || goto lose
icacls "%KOREN%\kopije" /grant "*S-1-5-20:(OI)(CI)M" /q || goto lose

echo Kopiram program
robocopy "%~dp0program" "%KOREN%\program" /E /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 goto lose
copy /y "%~dp0pokreni.cmd" "%KOREN%\" >nul || goto lose
copy /y "%~dp0zaustavi.cmd" "%KOREN%\" >nul || goto lose
copy /y "%~dp0ukloni.cmd" "%KOREN%\" >nul || goto lose

"%KOREN%\program\SmartGrid.Web.exe" --napravi-podesavanja "%KOREN%\podesavanja\podesavanja.json" || goto lose

echo.
echo Program je instaliran, ali jos ne radi.
echo 1. Stavi sertifikat u %KOREN%\podesavanja i upisi njegovu lozinku u podesavanja.json.
echo 2. Pokreni %KOREN%\pokreni.cmd kao administrator.
if "%~2"=="" pause
exit /b 0

:lose
echo.
echo Instalacija nije zavrsena.
if "%~2"=="" pause
exit /b 1
