// The extern "C" constructors cannot be passed directly as FnOnce callbacks.
#![allow(clippy::redundant_closure)]

//! Runs the language-neutral commands fixtures (tests/fixtures/commands)
//! through the C ABI the hosts use: `fixtureTranscript` checks every
//! expectation, then the transcript is replayed call by call on fresh
//! handles, the same way the Swift probe and Tests/NativeCommands replay it.

use std::collections::HashMap;
use std::ffi::{CStr, CString};
use std::fs;
use std::path::Path;

use SkydiveCore::ffi::skydive_string_free;
use SkydiveCore::ffi_commands::{SkydiveCommands, skydive_commands_call, skydive_commands_free, skydive_commands_new};
use SkydiveCore::history::fixture::same;
use serde_json::{Value, json};

fn call(handle: *mut SkydiveCommands, request: &Value) -> Value {
    let request = CString::new(request.to_string()).unwrap();
    unsafe {
        let raw = skydive_commands_call(handle, request.as_ptr());
        assert!(!raw.is_null());
        let text = CStr::from_ptr(raw).to_str().unwrap().to_owned();
        skydive_string_free(raw);
        serde_json::from_str(&text).unwrap()
    }
}

fn fixtures() -> Vec<(String, Value)> {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/commands");
    let mut files: Vec<_> = fs::read_dir(&directory)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .filter(|path| path.extension().is_some_and(|ext| ext == "json"))
        .collect();
    files.sort();
    assert!(!files.is_empty(), "no fixtures in {}", directory.display());
    files
        .iter()
        .map(|path| {
            let name = path.file_name().unwrap().to_string_lossy().into_owned();
            (name, serde_json::from_slice(&fs::read(path).unwrap()).unwrap())
        })
        .collect()
}

#[test]
fn commands_fixtures_through_the_abi() {
    let (mut files, mut calls) = (0, 0);
    for (name, fixture) in fixtures() {
        let result = call(std::ptr::null_mut(), &json!({"op": "fixtureTranscript", "fixture": fixture}));
        let transcript = result["ok"].as_array().unwrap_or_else(|| panic!("{name}: {}", result["message"]));
        let mut handles: HashMap<String, *mut SkydiveCommands> = HashMap::new();
        for (index, entry) in transcript.iter().enumerate() {
            let handle = match entry["session"].as_str() {
                Some(name) => *handles.entry(name.to_owned()).or_insert_with(|| skydive_commands_new()),
                None => std::ptr::null_mut(),
            };
            let found = call(handle, &entry["request"]);
            assert!(same(&found, &entry["response"]), "{name} call {index}: replay differs");
        }
        for handle in handles.into_values() {
            unsafe { skydive_commands_free(handle) };
        }
        files += 1;
        calls += transcript.len();
    }
    eprintln!("{files} commands fixtures, {calls} calls replayed");
}

#[test]
fn malformed_requests_are_errors_not_crashes() {
    let handle = skydive_commands_new();
    for request in [json!({}), json!({"op": "nope"}), json!({"op": "receive"}), json!({"op": "action", "command": 1})] {
        assert_eq!(call(handle, &request)["error"], "badRequest", "{request}");
    }
    assert_eq!(call(std::ptr::null_mut(), &json!({"op": "startNext"}))["error"], "badRequest");
    unsafe {
        let raw = skydive_commands_call(handle, c"not json".as_ptr());
        assert_eq!(CStr::from_ptr(raw).to_str().unwrap(), r#"{"error":"badRequest","message":"request is not UTF-8 JSON"}"#);
        skydive_string_free(raw);
        skydive_commands_free(handle);
    }
}

#[test]
fn every_official_action_kind_keeps_its_official_scope() {
    use SkydiveCore::commands::scope::{Activity, Scope};
    let official = [
        ("computer.move", Scope::Pointer),
        ("computer.angle", Scope::Pointer),
        ("computer.scroll", Scope::Pointer),
        ("computer.click", Scope::Button),
        ("computer.drag", Scope::Button),
        ("computer.press", Scope::Keyboard),
        ("computer.hold", Scope::Keyboard),
        ("computer.hotkey", Scope::Keyboard),
        ("computer.text", Scope::Keyboard),
        ("computer.line", Scope::Drawing),
        ("computer.annotations.clear", Scope::Drawing),
        ("computer.task.finish", Scope::Passive),
        ("computer.sleep", Scope::Passive),
        ("computer.wait", Scope::Passive),
        ("computer.confirm.cancel", Scope::Passive),
        ("computer.release", Scope::Passive),
    ];
    for (kind, scope) in official {
        assert_eq!(Scope::of(kind), scope, "{kind}");
    }
    let confirm = Scope::of("computer.confirm");
    assert!(Activity::ALL.iter().all(|activity| activity.conflicts(confirm) == activity.conflicts(Scope::Button)));
}
