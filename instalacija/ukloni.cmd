@echo off
rem Zaustavlja aplikaciju i uklanja njen zadatak. Podatke ne brise.
setlocal

call "%~dp0zaustavi.cmd" bez-pauze || goto lose
schtasks /delete /tn "Smart Grid DMS" /f || goto lose
echo.
echo Aplikacija vise ne radi i nece se pokretati.
echo Program, podesavanja, baza i kopije su i dalje u %~dp0
echo Kada vise nisu potrebni, obrisi tu fasciklu.
if "%~1"=="" pause
exit /b 0

:lose
echo.
echo Aplikacija nije uklonjena.
if "%~1"=="" pause
exit /b 1
