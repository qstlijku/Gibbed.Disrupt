@echo off
rem Double-click: repack.bat hybrid (original bytes + Downloads\wd1_overlay), then wait for a key.
call "%~dp0repack.bat" hybrid %*
pause
