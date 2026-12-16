@echo off
setlocal
cd /d "%~dp0"
if "%~1"=="" (
    echo Usage: BuildNative.cmd fresh-output-directory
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
call .\BuildGpuVideo.cmd "obj\native-x64" || exit /b 1
dotnet publish OpenSkydive.csproj -c Release -r win-x64 --self-contained true -o "%~1" || exit /b 1
copy /y "obj\native-x64\SkydiveCore.dll" "%~1\" >nul || exit /b 1
for %%G in (AMD NVIDIA) do copy /y "obj\native-x64\NativeVideo%%G.exe" "%~1\" >nul || exit /b 1
