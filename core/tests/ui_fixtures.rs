// The extern "C" constructors cannot be passed directly as FnOnce callbacks.
#![allow(clippy::redundant_closure)]

//! Runs the language-neutral UI fixtures (tests/fixtures/ui) through the C
//! ABI the hosts use: `fixtureTranscript` checks every expectation, then the
//! transcript is replayed call by call on fresh handles, the same way the
//! Swift probe and Tests/WindowsUI do. Also checks that every catalog id the
//! Swift and C# clients name exists, so a typo fails here rather than
//! showing an id on screen.

use std::collections::HashMap;
use std::ffi::{CStr, CString};
use std::fs;
use std::path::Path;

use SkydiveCore::ffi::skydive_string_free;
use SkydiveCore::ffi_ui::{SkydiveUI, skydive_ui_call, skydive_ui_free, skydive_ui_new};
use SkydiveCore::history::fixture::same;
use SkydiveCore::ui::copy;
use serde_json::{Value, json};

fn call(handle: *mut SkydiveUI, request: &Value) -> Value {
    let request = CString::new(request.to_string()).unwrap();
    unsafe {
        let raw = skydive_ui_call(handle, request.as_ptr());
        assert!(!raw.is_null());
        let text = CStr::from_ptr(raw).to_str().unwrap().to_owned();
        skydive_string_free(raw);
        serde_json::from_str(&text).unwrap()
    }
}

#[test]
fn ui_fixtures_through_the_abi() {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/ui");
    let mut files: Vec<_> = fs::read_dir(&directory)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .filter(|path| path.extension().is_some_and(|ext| ext == "json"))
        .collect();
    files.sort();
    assert!(files.len() >= 5, "fixtures missing in {}", directory.display());
    let mut calls = 0;
    for path in files {
        let name = path.file_name().unwrap().to_string_lossy().into_owned();
        let fixture: Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
        let result = call(std::ptr::null_mut(), &json!({"op": "fixtureTranscript", "fixture": fixture}));
        let transcript = result["ok"].as_array().unwrap_or_else(|| panic!("{name}: {}", result["message"]));
        let mut handles: HashMap<String, *mut SkydiveUI> = HashMap::new();
        for (index, entry) in transcript.iter().enumerate() {
            let handle = match entry["session"].as_str() {
                Some(name) => *handles.entry(name.to_owned()).or_insert_with(|| skydive_ui_new()),
                None => std::ptr::null_mut(),
            };
            let found = call(handle, &entry["request"]);
            assert!(same(&found, &entry["response"]), "{name} call {index}: replay differs");
        }
        calls += transcript.len();
        for handle in handles.into_values() {
            unsafe { skydive_ui_free(handle) };
        }
    }
    assert!(calls >= 70, "only {calls} calls");
}

/// Every string literal shaped like a catalog id (`"notice.expired"`, also inside a ternary)
/// in the Swift and C# sources.
#[test]
fn every_id_the_clients_name_exists() {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("..");
    let pattern = regex::Regex::new(
        r#""((?:app|status|setup|composer|menu|settings|confirm|notice|failure|windows|shortcut|account)\.[A-Za-z.]+)""#,
    )
    .unwrap();
    let mut total = 0;
    for (directory, extension) in [("clients/macos", "swift"), ("clients/windows", "cs")] {
        let mut seen = 0;
        let mut pending = vec![root.join(directory)];
        while let Some(folder) = pending.pop() {
            for entry in fs::read_dir(folder).unwrap() {
                let entry = entry.unwrap();
                let path = entry.path();
                if entry.file_type().unwrap().is_dir() {
                    if !matches!(entry.file_name().to_str(), Some("bin" | "obj")) {
                        pending.push(path);
                    }
                } else if path.extension().is_some_and(|ext| ext == extension) {
                    let source = fs::read_to_string(&path).unwrap();
                    for capture in pattern.captures_iter(&source) {
                        let id = &capture[1];
                        assert!(copy::lookup(id).is_some(), "{}: no catalog text {id}", path.display());
                        seen += 1;
                    }
                }
            }
        }
        assert!(seen > 0, "no catalog references found in {directory}");
        total += seen;
    }
    assert!(total >= 95, "only {total} catalog references found");
}
