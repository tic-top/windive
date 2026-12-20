@echo off
set "arch=x64"
set "rustTarget=x86_64-pc-windows-msvc"
if not defined VSCMD_ARG_TGT_ARCH exit /b 0
if /i "%VSCMD_ARG_TGT_ARCH%"=="x64" exit /b 0
if /i not "%VSCMD_ARG_TGT_ARCH%"=="arm64" exit /b 2
set "arch=arm64"
set "rustTarget=aarch64-pc-windows-msvc"
exit /b 0
