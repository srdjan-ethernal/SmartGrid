@echo off
rem Pravi spisak potrebnih podataka, prazne obrasce i popunjene primere u fascikli "obrasci" pored ove datoteke.
"%~dp0program\SmartGrid.Web.exe" --obrasci "%~dp0obrasci"
set "ISHOD=%errorlevel%"
if "%~1"=="" pause
exit /b %ISHOD%
