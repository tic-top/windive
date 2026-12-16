@echo off
setlocal
if "%~1"=="" (
    echo Usage: BuildGpuProbe.cmd output-directory
    exit /b 2
)
if not exist "%~1\" mkdir "%~1" || exit /b 1
cl /nologo /std:c++20 /EHsc /O2 /utf-8 "%~dp0GpuProbe.cpp" /Fo"%~1\GpuProbeAMD.obj" /Fe"%~1\GpuProbeAMD.exe" || exit /b 1
cl /nologo /std:c++20 /EHsc /O2 /utf-8 /DGPU_PROBE_OPTIMUS "%~dp0GpuProbe.cpp" /Fo"%~1\GpuProbeNVIDIA.obj" /Fe"%~1\GpuProbeNVIDIA.exe" || exit /b 1
