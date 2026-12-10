@echo off
rem Repacks WD1 world archives from the original backup (worlds\windy_cityo) with WD1Repack
rem (XMemCompress, original tight layout) and installs them into the game's worlds\windy_city.
rem
rem   repack.bat               windy_city_cache (default)
rem   repack.bat windy_city    the main archive (about 3.5 to 4 hours)
rem   repack.bat all           both
rem   repack.bat <name> --compare    extra WD1Repack options go after the name
rem   repack.bat hybrid        both, original bytes copied + the loose files in Downloads\wd1_overlay
rem                            replacing / adding entries (only those get compressed; takes minutes)
rem
rem Each archive is written as .tmp and swapped in only when complete, so a failed run leaves the
rem installed files as they were. windy_city_english is not touched.
setlocal
set "EXE=%~dp0bin\Release\net48\WD1Repack.exe"
set "WORLDS=C:\Program Files (x86)\Steam\steamapps\common\Watch_Dogs\data_win64\worlds"

if not exist "%EXE%" (
    echo WD1Repack.exe not found, build the project first: %EXE%
    exit /b 1
)

set "NAMES=%~1"
if "%NAMES%"=="" set "NAMES=windy_city_cache"
set "EXTRA="
if /i "%NAMES%"=="all" set "NAMES=windy_city windy_city_cache"
if /i "%NAMES%"=="hybrid" (
    set "NAMES=windy_city windy_city_cache"
    set "EXTRA= --mode raw --overlay"
)
shift
:collect
if "%~1"=="" goto run
set "EXTRA=%EXTRA% %1"
shift
goto collect

:run
echo Repacking %NAMES% from "%WORLDS%\windy_cityo" into "%WORLDS%\windy_city"
"%EXE%" --src "%WORLDS%\windy_cityo" --dst "%WORLDS%\windy_city" --names %NAMES% --tight%EXTRA%
if errorlevel 1 (
    echo WD1Repack failed, installed files unchanged
    exit /b 1
)
echo Done.
