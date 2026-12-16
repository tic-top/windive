@echo off
setlocal
if "%~1"=="" exit /b 2
if not exist "%~1\" mkdir "%~1" || exit /b 1
rem Shared logic is the Rust crate in ..\core. NativeVideo*.exe load SkydiveCore.dll from their own directory.
where cargo >nul 2>&1 || (
    echo Install Rust first: winget install Rustlang.Rustup
    exit /b 1
)
cargo build --release --locked --lib --target x86_64-pc-windows-msvc --manifest-path "%~dp0..\core\Cargo.toml" || exit /b 1
set "core=%~dp0..\core\target\x86_64-pc-windows-msvc\release"
copy /y "%core%\SkydiveCore.dll" "%~1\" >nul || exit /b 1
set "flags=/nologo /std:c++20 /EHsc /O2 /fp:precise /utf-8"
cl %flags% /I"%~dp0..\core\include" "%~dp0GpuVideo.cpp" /Fo"%~1\NativeVideoAMD.obj" /Fe"%~1\NativeVideoAMD.exe" /link "%core%\SkydiveCore.dll.lib" || exit /b 1
cl %flags% /I"%~dp0..\core\include" /DGPU_PROBE_OPTIMUS "%~dp0GpuVideo.cpp" /Fo"%~1\NativeVideoNVIDIA.obj" /Fe"%~1\NativeVideoNVIDIA.exe" /link "%core%\SkydiveCore.dll.lib" || exit /b 1
