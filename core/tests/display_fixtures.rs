// The extern "C" constructors cannot be passed directly as FnOnce callbacks.
#![allow(clippy::redundant_closure)]

//! Runs the language-neutral display fixtures (tests/fixtures/display)
//! through the C ABI the hosts use: `fixtureTranscript` checks every
//! expectation, then the transcript is replayed call by call on fresh
//! handles, the same way `OpenSkydive --mac-probe` and
//! Tests/WindowsInspection replay it.

use std::collections::HashMap;
use std::ffi::{CStr, CString};
use std::fs;
use std::path::Path;

use SkydiveCore::ffi::skydive_string_free;
use SkydiveCore::ffi_display::{SkydiveDisplay, skydive_display_call, skydive_display_free, skydive_display_new};
use SkydiveCore::history::fixture::same;
use serde_json::{Value, json};

fn call(handle: *mut SkydiveDisplay, request: &Value) -> Value {
    let request = CString::new(request.to_string()).unwrap();
    unsafe {
        let raw = skydive_display_call(handle, request.as_ptr());
        assert!(!raw.is_null());
        let text = CStr::from_ptr(raw).to_str().unwrap().to_owned();
        skydive_string_free(raw);
        serde_json::from_str(&text).unwrap()
    }
}

#[test]
fn display_fixtures_through_the_abi() {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/display");
    let mut files: Vec<_> = fs::read_dir(&directory)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .filter(|path| path.extension().is_some_and(|ext| ext == "json"))
        .collect();
    files.sort();
    assert!(files.len() >= 4, "fixtures missing in {}", directory.display());
    let mut calls = 0;
    for path in &files {
        let name = path.file_name().unwrap().to_string_lossy().into_owned();
        let fixture: Value = serde_json::from_slice(&fs::read(path).unwrap()).unwrap();
        let result = call(std::ptr::null_mut(), &json!({"op": "fixtureTranscript", "fixture": fixture}));
        let transcript = result["ok"].as_array().unwrap_or_else(|| panic!("{name}: {}", result["message"]));
        let mut handles: HashMap<String, *mut SkydiveDisplay> = HashMap::new();
        for (index, entry) in transcript.iter().enumerate() {
            let handle = match entry["session"].as_str() {
                Some(name) => *handles.entry(name.to_owned()).or_insert_with(|| skydive_display_new()),
                None => std::ptr::null_mut(),
            };
            let found = call(handle, &entry["request"]);
            assert!(same(&found, &entry["response"]), "{name} call {index}: replay differs");
        }
        for handle in handles.into_values() {
            unsafe { skydive_display_free(handle) };
        }
        calls += transcript.len();
    }
    eprintln!("{} display fixtures, {calls} calls replayed", files.len());
}

#[test]
fn malformed_requests_are_errors_not_crashes() {
    let handle = skydive_display_new();
    for request in [json!({}), json!({"op": "nope"}), json!({"op": "layout"}), json!({"op": "route", "command": 1})] {
        assert_eq!(call(handle, &request)["error"], "badRequest", "{request}");
    }
    assert_eq!(call(std::ptr::null_mut(), &json!({"op": "route", "command": "pass"}))["error"], "badRequest");
    assert_eq!(call(std::ptr::null_mut(), &json!({"op": "fixtureTranscript"}))["error"], "badRequest");
    unsafe { skydive_display_free(handle) };
}
