// The extern "C" constructors cannot be passed directly as FnOnce callbacks.
#![allow(clippy::redundant_closure)]

//! Runs the language-neutral history fixtures (tests/fixtures/history) through
//! the C ABI the hosts use: `fixtureTranscript` checks every expectation, then
//! the transcript is replayed call by call on fresh handles, the same way the
//! Swift probe and Tests/WindowsHistory replay it.

use std::collections::HashMap;
use std::ffi::{CStr, CString};
use std::fs;
use std::path::Path;

use SkydiveCore::ffi::{
    SkydiveHistory, skydive_history_call, skydive_history_free, skydive_history_new, skydive_string_free,
};
use SkydiveCore::history::fixture::same;
use serde_json::{Value, json};

fn call(handle: *mut SkydiveHistory, request: &Value, now: f64) -> Value {
    let request = CString::new(request.to_string()).unwrap();
    unsafe {
        let raw = skydive_history_call(handle, request.as_ptr(), now);
        assert!(!raw.is_null());
        let text = CStr::from_ptr(raw).to_str().unwrap().to_owned();
        skydive_string_free(raw);
        serde_json::from_str(&text).unwrap()
    }
}

fn fixtures() -> Vec<(String, Value)> {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/history");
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
fn history_fixtures_through_the_abi() {
    let (mut files, mut calls) = (0, 0);
    for (name, fixture) in fixtures() {
        let result = call(std::ptr::null_mut(), &json!({"op": "fixtureTranscript", "fixture": fixture}), 0.0);
        let transcript = result["ok"].as_array().unwrap_or_else(|| panic!("{name}: {}", result["message"]));
        let mut handles: HashMap<String, *mut SkydiveHistory> = HashMap::new();
        for (index, entry) in transcript.iter().enumerate() {
            let handle = match entry["history"].as_str() {
                Some(name) => *handles.entry(name.to_owned()).or_insert_with(|| skydive_history_new()),
                None => std::ptr::null_mut(),
            };
            let found = call(handle, &entry["request"], entry["now"].as_f64().unwrap());
            assert!(same(&found, &entry["response"]), "{name} call {index}: replay differs");
        }
        for handle in handles.into_values() {
            unsafe { skydive_history_free(handle) };
        }
        files += 1;
        calls += transcript.len();
    }
    assert!(calls > 446, "{files} fixtures, only {calls} calls");
}

#[test]
fn ledger_storage_format_known_answer() {
    let fixture: Value =
        serde_json::from_str(include_str!("fixtures/history/ledger-format/known-answer.json")).unwrap();
    let format = call(std::ptr::null_mut(), &json!({"op":"ledgerFormat"}), 0.0);
    for (field, expected) in fixture["format"].as_object().unwrap() {
        assert_eq!(&format["ok"][field], expected, "{field}");
    }
    assert_eq!(format["ok"]["initializeSQL"], fixture["legacySchema"]);
    assert_eq!(format["ok"]["markerSlot"], fixture["marker"]["slot"]);
    assert_eq!(format["ok"]["markerAAD"], fixture["marker"]["aad"]);
    assert_eq!(
        call(std::ptr::null_mut(), &json!({"op":"ledgerFormat","initializeSQL":"DROP TABLE state"}), 0.0),
        format,
    );
    let scope = call(
        std::ptr::null_mut(),
        &json!({"op":"ledgerScope", "account":fixture["account"], "target":fixture["target"]}),
        0.0,
    );
    assert_eq!(scope["ok"], fixture["scope"]);
    let aad = call(std::ptr::null_mut(), &json!({"op":"ledgerRowAAD", "slot":fixture["row"]["slot"]}), 0.0);
    assert_eq!(aad["ok"]["aad"], fixture["row"]["aad"]);
    for invalid in ["AA==", "!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!"] {
        let bad_slot = call(std::ptr::null_mut(), &json!({"op":"ledgerRowAAD", "slot":invalid}), 0.0);
        assert_eq!(bad_slot["error"], "badRequest");
    }
}

#[test]
fn malformed_requests_are_errors_not_crashes() {
    let handle = skydive_history_new();
    for request in [json!({}), json!({"op": "nope"}), json!({"op": "receive"}), json!({"op": "open", "mode": "resume"})]
    {
        let found = call(handle, &request, 0.0);
        assert_eq!(found["error"], "badRequest", "{request}");
        assert!(found["state"].is_object());
    }
    let found = unsafe { skydive_history_call(handle, std::ptr::null(), 0.0) };
    unsafe {
        assert!(CStr::from_ptr(found).to_str().unwrap().contains("badRequest"));
        skydive_string_free(found);
        skydive_history_free(handle);
    }
}

#[test]
fn continuation_blob_round_trips() {
    let handle = skydive_history_new();
    call(handle, &json!({"op": "open", "mode": "owner", "account": "a", "target": "t"}), 0.0);
    call(handle, &json!({"op": "receive", "event": {"type": "session.created", "session": {"id": "s1"}}}), 0.0);
    call(handle, &json!({"op": "recordSelectedText", "text": "hello", "sessionId": "s1"}), 0.0);
    let made = call(handle, &json!({"op": "makeContinuation", "account": "a", "target": "t"}), 0.0)["ok"].clone();
    assert_eq!(made["texts"], json!(["hello"]));
    let next = skydive_history_new();
    let opened = call(
        next,
        &json!({"op": "open", "mode": "resume", "sessionId": "s2",
        "continuation": made["continuation"], "account": "a", "target": "t"}),
        0.0,
    );
    assert_eq!(opened["ok"], Value::Null, "{opened}");
    let created =
        call(next, &json!({"op": "receive", "event": {"type": "session.created", "session": {"id": "s2"}}}), 0.0);
    assert_eq!(created["state"]["localSnapshot"]["texts"], json!(["hello"]));
    let wrong = call(
        next,
        &json!({"op": "sessionFields", "continuation": made["continuation"], "account": "b", "target": "t"}),
        0.0,
    );
    assert_eq!(wrong["error"], "sessionMismatch", "stateless ops also answer on a handle");
    let fields = call(
        std::ptr::null_mut(),
        &json!({"op": "sessionFields", "continuation": made["continuation"], "account": "a", "target": "t"}),
        0.0,
    );
    assert_eq!(fields["ok"], json!({}), "no checkpoint, so nothing to offer: {fields}");
    unsafe {
        skydive_history_free(handle);
        skydive_history_free(next);
    }
}
