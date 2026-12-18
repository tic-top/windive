@echo off
setlocal
if "%~1"=="" exit /b 2
if not exist "%~1\" mkdir "%~1" || exit /b 1
set "coreRoot=%~dp0..\..\core"
where cargo >nul 2>&1 || (
    echo Install Rust first: winget install Rustlang.Rustup
    exit /b 1
)
set "target=%coreRoot%\target"
set "command=build"
if "%~2"=="--dev" (
    set "target=%coreRoot%\target\win-dev"
    set "command=rustc --crate-type cdylib"
    set "CARGO_PROFILE_RELEASE_LTO=off"
    set "CARGO_PROFILE_RELEASE_CODEGEN_UNITS=16"
    set "CARGO_PROFILE_RELEASE_INCREMENTAL=true"
)
call "%~dp0BuildTarget.cmd" || exit /b 1
cargo %command% --release --locked --lib --target %rustTarget% --manifest-path "%coreRoot%\Cargo.toml" --target-dir "%target%" || exit /b 1
copy /y "%target%\%rustTarget%\release\SkydiveCore.dll" "%~1\" >nul || exit /b 1
