@echo off
setlocal
if "%~1"=="" exit /b 2
call "%~dp0BuildCore.cmd" "%~1" || exit /b 1
call "%~dp0BuildGpu.cmd" NativeVideo "%~1" || exit /b 1
