#!/bin/bash
# Builds the Rust core as a universal static library for the macOS app:
# core/build/apple/libSkydiveCore.a (arm64 + x86_64). build.sh runs this first.
set -euo pipefail
cd "$(dirname "$0")"
export PATH="/opt/homebrew/opt/rustup/bin:$HOME/.cargo/bin:$PATH"
command -v cargo >/dev/null || { echo "Install Rust first: brew install rustup && rustup default stable" >&2; exit 1; }
export MACOSX_DEPLOYMENT_TARGET=14.0
targets=(aarch64-apple-darwin x86_64-apple-darwin)
rustup target add "${targets[@]}" >/dev/null 2>&1 || true
libs=()
for target in "${targets[@]}"; do
    cargo build --release --locked --lib --target "$target"
    libs+=("target/$target/release/libSkydiveCore.a")
done
mkdir -p build/apple
lipo -create "${libs[@]}" -output build/apple/libSkydiveCore.a
echo "built core/build/apple/libSkydiveCore.a"
