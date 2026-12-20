@echo off
setlocal
if not "%~1"=="NativeVideo" if not "%~1"=="VideoObjects" exit /b 2
if "%~2"=="" exit /b 2
set "out=%~f2"
cd /d "%~dp0" || exit /b 1
if not exist "%out%\" mkdir "%out%" || exit /b 1
call .\BuildTarget.cmd || exit /b 1
set "cache=obj\gpu-%arch%-%VCToolsVersion%-%WindowsSDKVersion:\=%"
set "target=..\..\core\target"
if "%~3"=="--dev" (
    set "target=%target%\win-dev"
    set "cache=%cache%-dev"
)
if not exist "%cache%\" mkdir "%cache%" || exit /b 1
nmake /nologo /f Gpu.mak CACHE=%cache% TARGET=%target%\%rustTarget% %~1 || exit /b 1
if "%~1"=="VideoObjects" exit /b 0
copy /y "%cache%\NativeVideo.exe" "%out%\" >nul || exit /b 1
