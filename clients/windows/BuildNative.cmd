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
call .\BuildTarget.cmd || exit /b 1
set "publishArgs=publish OpenSkydive.csproj -c Release -r win-%arch% --self-contained true -p:DesktopApp=%desktop% -p:IntermediateOutputPath=obj/Release/%flavor%-%arch%/ -p:OutputPath=bin/Release/%flavor%-%arch%/"
if /i "%~1"=="--dev" (
    node BuildDev.mjs %publishArgs% || exit /b 1
    exit /b 0
)
if /i "%~3"=="--preview-arm64" (
    if not "%arch%"=="arm64" exit /b 2
    if not "%desktop%"=="true" exit /b 2
) else if not "%arch%"=="x64" (
    echo ARM64 requires --dev or --desktop --preview-arm64.
    exit /b 2
)
if exist "%~1\" (
    echo Choose a new output directory.
    exit /b 2
)
where cl >nul 2>&1 || (
    echo Run from the VS 2022 x64 Native Tools command prompt.
    exit /b 1
)
call .\BuildGpuVideo.cmd "obj\native-%arch%" || exit /b 1
dotnet %publishArgs% -o "%~1" || exit /b 1
for %%G in (SkydiveCore.dll NativeVideo.exe) do copy /y "obj\native-%arch%\%%G" "%~1\" >nul || exit /b 1
if not "%WINDIVE_RTC_EXTERNAL_BUILD%"=="1" call .\BuildRtc.cmd "%~1" || exit /b 1
