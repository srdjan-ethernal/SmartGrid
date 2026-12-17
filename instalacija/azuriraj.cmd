@echo off
rem Nova verzija programa. Upotreba: azuriraj.cmd [fascikla], bez fascikle C:\SmartGridDms
setlocal
set "KOREN=%~1"
if "%KOREN%"=="" set "KOREN=C:\SmartGridDms"

fltmc >nul 2>&1
if errorlevel 1 (
  echo Pokreni ovu datoteku kao administrator.
  goto lose
)
if not exist "%KOREN%\program\SmartGrid.Web.exe" (
  echo U %KOREN% nema aplikacije. Za prvu instalaciju pokreni instaliraj.cmd.
  goto lose
)
if /i "%~dp0"=="%KOREN%\" (
  echo Pokreni azuriraj.cmd iz fascikle novog paketa.
  goto lose
)

call "%KOREN%\zaustavi.cmd" bez-pauze || goto lose
echo Prethodna verzija ostaje u %KOREN%\program-prethodni
if exist "%KOREN%\program-prethodni" rmdir /s /q "%KOREN%\program-prethodni"
if exist "%KOREN%\program-prethodni" goto lose
move "%KOREN%\program" "%KOREN%\program-prethodni" >nul || goto lose
robocopy "%~dp0program" "%KOREN%\program" /E /NFL /NDL /NJH /NJS /NP >nul
if errorlevel 8 goto vrati
copy /y "%~dp0pokreni.cmd" "%KOREN%\" >nul
copy /y "%~dp0zaustavi.cmd" "%KOREN%\" >nul
copy /y "%~dp0ukloni.cmd" "%KOREN%\" >nul

rem Pre izmene baze aplikacija sama pravi njenu kopiju.
call "%KOREN%\pokreni.cmd" bez-pauze || goto lose
echo Nova verzija radi.
if "%~2"=="" pause
exit /b 0

:vrati
echo Nova verzija nije iskopirana, vracam prethodnu.
rmdir /s /q "%KOREN%\program"
move "%KOREN%\program-prethodni" "%KOREN%\program" >nul
call "%KOREN%\pokreni.cmd" bez-pauze

:lose
echo.
echo Nova verzija ne radi. Kako se vraca prethodna pise u uputstvu za instalaciju.
if "%~2"=="" pause
exit /b 1
