// The extern "C" constructors cannot be passed directly as FnOnce callbacks.
#![allow(clippy::redundant_closure)]

//! Runs tests/fixtures/annotations through `skydive_annotations_call`:
//! `fixtureTranscript` checks every expectation, then each call is replayed,
//! as `OpenSkydive --mac-probe` and Tests/WindowsCanvas do.

use std::ffi::{CStr, CString};
use std::fs;
use std::path::Path;

use SkydiveCore::ffi::skydive_string_free;
use SkydiveCore::ffi_annotations::{
    SkydiveAnnotations, skydive_annotations_call, skydive_annotations_free, skydive_annotations_new,
};
use SkydiveCore::history::fixture::same;
use serde_json::{Value, json};
use std::collections::HashMap;

fn call(request: &Value) -> Value {
    call_on(std::ptr::null_mut(), request)
}

fn call_on(handle: *mut SkydiveAnnotations, request: &Value) -> Value {
    let request = CString::new(request.to_string()).unwrap();
    unsafe {
        let raw = skydive_annotations_call(handle, request.as_ptr());
        assert!(!raw.is_null());
        let text = CStr::from_ptr(raw).to_str().unwrap().to_owned();
        skydive_string_free(raw);
        serde_json::from_str(&text).unwrap()
    }
}

#[test]
fn annotations_fixtures_through_the_abi() {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/annotations");
    let mut files: Vec<_> = fs::read_dir(&directory)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .filter(|path| path.extension().is_some_and(|ext| ext == "json"))
        .collect();
    files.sort();
    assert!(!files.is_empty());
    let mut calls = 0;
    for path in &files {
        let fixture: Value = serde_json::from_slice(&fs::read(path).unwrap()).unwrap();
        let result = call(&json!({"op": "fixtureTranscript", "fixture": fixture}));
        let transcript = result["ok"].as_array().unwrap_or_else(|| panic!("{}: {}", path.display(), result["message"]));
        let mut handles: HashMap<String, *mut SkydiveAnnotations> = HashMap::new();
        for (index, entry) in transcript.iter().enumerate() {
            let handle = match entry["session"].as_str() {
                Some(name) => *handles.entry(name.to_owned()).or_insert_with(|| skydive_annotations_new()),
                None => std::ptr::null_mut(),
            };
            let found = call_on(handle, &entry["request"]);
            assert!(same(&found, &entry["response"]), "{} call {index}: {found}", path.display());
        }
        for handle in handles.into_values() {
            unsafe { skydive_annotations_free(handle) };
        }
        calls += transcript.len();
    }
    eprintln!("{} annotations fixtures, {calls} calls replayed", files.len());
}

/// Every effect and shape in the fixtures belongs to the closed sets of
/// `effectKinds`, and every member of those sets occurs in some fixture.
#[test]
fn fixtures_cover_the_effect_and_shape_sets() {
    let declared = call(&json!({"op": "effectKinds"}))["ok"].clone();
    let set = |key: &str| -> Vec<String> {
        declared[key].as_array().unwrap().iter().map(|v| v.as_str().unwrap().to_owned()).collect()
    };
    let (kinds, shapes) = (set("kinds"), set("shapes"));
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/annotations");
    let (mut seen_kinds, mut seen_shapes) = (Vec::new(), Vec::new());
    for entry in fs::read_dir(&directory).unwrap() {
        let path = entry.unwrap().path();
        if path.extension().is_none_or(|ext| ext != "json") {
            continue;
        }
        let fixture: Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
        let transcript = call(&json!({"op": "fixtureTranscript", "fixture": fixture}))["ok"].clone();
        for entry in transcript.as_array().unwrap() {
            let ok = &entry["response"]["ok"];
            if let Some(shape) = ok.get("shape").and_then(Value::as_str) {
                seen_shapes.push(shape.to_owned());
            }
            for effect in ok.get("effects").and_then(Value::as_array).into_iter().flatten() {
                let op = effect["op"].as_str().unwrap().to_owned();
                assert!(kinds.contains(&op), "{}: effect {op} is not declared", path.display());
                if let Some(shape) = effect.pointer("/add/shape").and_then(Value::as_str) {
                    assert!(shapes.contains(&shape.to_owned()), "{}: shape {shape} is not declared", path.display());
                    seen_shapes.push(shape.to_owned());
                }
                seen_kinds.push(op);
            }
        }
    }
    for kind in &kinds {
        assert!(seen_kinds.contains(kind), "no fixture produces effect {kind}");
    }
    for shape in &shapes {
        assert!(seen_shapes.contains(shape), "no fixture produces shape {shape}");
    }
}

#[test]
fn malformed_requests_are_errors_not_crashes() {
    for request in [
        json!({}),
        json!({"op": "mark"}),
        json!({"op": "mark", "command": {"type": 1}}),
        json!({"op": "perform"}),
        json!({"op": "items"}),
    ] {
        assert_eq!(call(&request)["error"], "badRequest", "{request}");
    }
}

#[test]
fn moving_more_ink_than_a_surface_holds_changes_nothing() {
    let handle = skydive_annotations_new();
    let ink = |points: &[&str]| {
        let fields = json!({"tool": "selection", "gesture": "stroke", "points": points});
        let frame = json!({"width": 8000, "height": 3000, "bounds": [0, 0, 8000, 3000]});
        call_on(
            handle,
            &json!({"op": "perform", "command": {"type": "computer.ink", "fields": fields}, "frame": frame}),
        )
    };
    let lasso = ["0,0", "1448,0", "1448,1448", "0,1448", "0,0"];
    for index in 0..48 {
        ink(&lasso);
        assert_eq!(ink(&["700,700", "3700,700"])["ok"]["handled"], true, "move {index}");
    }
    ink(&lasso);
    let before = call_on(handle, &json!({"op": "state"}));
    let refused = ink(&["700,700", "3700,700"])["ok"].clone();
    assert_eq!((&refused["refused"], &refused["effects"]), (&json!("unsupported"), &json!([])));
    assert_eq!(call_on(handle, &json!({"op": "state"})), before);
    assert_eq!(call_on(handle, &json!({"op": "counts"}))["ok"]["desktop"], 96);
    unsafe { skydive_annotations_free(handle) };
}
