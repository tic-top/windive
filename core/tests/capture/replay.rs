use std::ffi::{CStr, CString};
use std::fs;
use std::path::{Path, PathBuf};

use serde_json::Value;

use super::*;
use crate::ffi::skydive_string_free;

fn fixtures(name: &str) -> Vec<(PathBuf, Value)> {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures").join(name);
    let mut files: Vec<_> = fs::read_dir(directory)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .filter(|file| file.extension().is_some_and(|extension| extension == "json"))
        .collect();
    files.sort();
    assert!(!files.is_empty());
    files.into_iter().map(|file| (file.clone(), serde_json::from_slice(&fs::read(&file).unwrap()).unwrap())).collect()
}

fn replay<H>(
    name: &str,
    create: extern "C" fn() -> *mut H,
    invoke: unsafe extern "C" fn(*const H, *const c_char) -> *mut c_char,
    free: unsafe extern "C" fn(*mut H),
) {
    for (file, steps) in fixtures(name) {
        let handle = create();
        for (index, step) in steps.as_array().unwrap().iter().enumerate() {
            let request = CString::new(step["request"].to_string()).unwrap();
            let raw = unsafe { invoke(handle, request.as_ptr()) };
            assert!(!raw.is_null());
            let reply: Value = serde_json::from_slice(unsafe { CStr::from_ptr(raw) }.to_bytes()).unwrap();
            unsafe { skydive_string_free(raw) };
            assert_eq!(reply, step["response"], "{file:?} step {index}");
        }
        unsafe { free(handle) };
    }
}

#[test]
fn microphone_fixtures() {
    replay("microphone", skydive_microphone_new, skydive_microphone_call, skydive_microphone_free);
}

#[test]
fn display_follow_fixtures() {
    replay("display_follow", skydive_display_follow_new, skydive_display_follow_call, skydive_display_follow_free);
}

#[test]
fn encoder_fixtures() {
    for (file, cases) in fixtures("encoder") {
        for case in cases.as_array().unwrap() {
            let mut rate = EncoderRate::default();
            let ok = unsafe {
                skydive_encoder_rate(case["ceiling"].as_i64().unwrap(), case["estimate"].as_i64().unwrap(), &mut rate)
            };
            let expected = &case["rate"];
            assert_eq!(ok, !expected.is_null(), "{file:?} {case}");
            if ok {
                let actual = serde_json::json!({
                    "average": rate.average, "burstBytes": rate.burst_bytes, "burstSeconds": rate.burst_seconds,
                    "windowBytes": rate.window_bytes, "windowSeconds": rate.window_seconds,
                    "keyFrameFrames": rate.key_frame_frames, "keyFrameSeconds": rate.key_frame_seconds,
                    "maxQP": rate.max_qp,
                });
                assert_eq!(&actual, expected, "{file:?} {case}");
            }
        }
    }
    assert_eq!(encoder::START_BITRATE, 2_000_000);
}
