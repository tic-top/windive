@echo off
setlocal
if "%~1"=="" (
    echo Usage: BuildGpuProbe.cmd output-directory
    exit /b 2
)
call "%~dp0BuildGpu.cmd" GpuProbe "%~1" || exit /b 1
