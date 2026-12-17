use std::{env, path::PathBuf};

fn main() {
    println!("cargo:rerun-if-env-changed=TAILREMOTE_DIR");
    println!("cargo:rerun-if-changed=packetizer.c");
    let root = PathBuf::from(
        env::var_os("TAILREMOTE_DIR").expect("set TAILREMOTE_DIR to the TailRemote checkout"),
    );
    let source = root.join("tailrtc/src");
    let include = root.join("tailrtc/include");
    let shared = root.join("shared");
    println!("cargo:rerun-if-changed={}", shared.display());
    println!("cargo:rerun-if-changed={}", source.display());
    println!("cargo:rerun-if-changed={}", include.display());
    let mut build = cc::Build::new();
    build.std("c11").include(include).include(&source);
    let compiler = build.get_compiler();
    if compiler.is_like_msvc() && !compiler.is_like_clang_cl() {
        build.flag("/experimental:c11atomics");
    }
    build
        .file(shared.join("TailOpus.c"))
        .file(source.join("rtp_rtcp.c"))
        .file("packetizer.c")
        .compile("windive_tailrtc");
}
