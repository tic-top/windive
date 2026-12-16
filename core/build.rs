fn main() {
    #[cfg(feature = "c-reference")]
    reference();
}

#[cfg(feature = "c-reference")]
fn reference() {
    println!("cargo:rerun-if-changed=tests/reference");
    println!("cargo:rerun-if-changed=tests/abi");
    println!("cargo:rerun-if-changed=include");
    // The original C core, with every exported symbol renamed to ref_* so it can
    // live next to the Rust exports in one test binary.
    let mut reference = cc::Build::new();
    for name in [
        "skydive_batch",
        "skydive_fresh",
        "skydive_frame_prefix",
        "skydive_video_cadence_init",
        "skydive_video_cadence_delay",
        "skydive_video_cadence_reset",
    ] {
        reference.define(name, format!("ref_{name}").as_str());
    }
    reference
        .std("c11")
        .opt_level(2)
        .include("tests/reference/include")
        .file("tests/reference/SessionCore.c")
        .file("tests/reference/VideoCadence.c")
        .compile("skydive_reference");
    // Compiled against the shipped header and linked to the Rust exports, so a
    // header that drifts from the Rust ABI fails the test.
    cc::Build::new().std("c11").include("include").file("tests/abi/abi_check.c").compile("skydive_abi_check");
}
