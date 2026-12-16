@echo off
setlocal
cd /d "%~dp0" || exit /b 1
if "%~1"=="" (
    echo Usage: BuildNative.cmd fresh-output-directory ^| --dev [--desktop]
    exit /b 2
)
set "desktop=false"
if /i "%~2"=="--desktop" set "desktop=true"
set "flavor=console"
if "%desktop%"=="true" set "flavor=desktop"
set "publishArgs=publish OpenSkydive.csproj -c Release -r win-x64 --self-contained true -p:DesktopApp=%desktop% -p:IntermediateOutputPath=obj/Release/%flavor%-x64/ -p:OutputPath=bin/Release/%flavor%-x64/"
if /i "%~1"=="--dev" (
    node BuildDev.mjs %publishArgs% || exit /b 1
    exit /b 0
)
if exist "%~1\" (
    echo Choose a new output directory.
    exit /b 2
)
where cl >nul 2>&1 || (
    echo Run from the VS 2022 x64 Native Tools command prompt.
    exit /b 1
)
call .\BuildGpuVideo.cmd "obj\native-x64" || exit /b 1
dotnet %publishArgs% -o "%~1" || exit /b 1
for %%G in (SkydiveCore.dll NativeVideoAMD.exe NativeVideoNVIDIA.exe) do copy /y "obj\native-x64\%%G" "%~1\" >nul || exit /b 1
