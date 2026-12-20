@echo off
setlocal
if "%~1"=="" exit /b 2
call "%~dp0BuildTarget.cmd" || exit /b 1
set "CARGO_BUILD_TARGET=%rustTarget%"
set "CARGO_TARGET_DIR=%~dp0..\..\.build\tailrtc\target"
node "%~dp0..\tailrtc\build.mjs" || exit /b 1
set "release=%CARGO_TARGET_DIR%\%rustTarget%\release"
if not exist "%~1\licenses\" mkdir "%~1\licenses" || exit /b 1
copy /y "%release%\windive-rtc.exe" "%~1\" >nul || exit /b 1
copy /y "%release%\TailRemote-ThirdParty.md" "%~1\licenses\" >nul || exit /b 1
