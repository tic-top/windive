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
fn a_checkpoint_keeps_at_most_4096_items() {
    let update = |revision: u64, items: std::ops::Range<u64>| {
        let items: Vec<Value> = items
            .map(|index| {
                json!({"id": format!("session4/window1/item{index:06}"), "kind": "user_text", "task_ids": [1],
                    "revision": 1, "created": index, "expires_at": 10_000, "text": "kept"})
            })
            .collect();
        json!({"op": "receive", "on": "one", "now": 10, "replies": [], "issue": null, "event": {"type": "memory.update",
            "update": {"update_id": format!("update-{revision}"), "base_revision": revision, "next_task_id": 9,
                "upsert_tasks": [{"id": revision, "hidden": false, "title": "Task", "state": "active",
                    "request": "synthetic", "source": "typed", "created": 1}],
                "delete_task_ids": [], "upsert_files": [], "delete_file_ids": [], "upsert_items": items, "delete_item_ids": []}}})
    };
    let continuation = |expect: Value| {
        json!({"op": "continuation", "on": "one", "account": "fixture", "target": "offline", "now": 10, "expect": expect})
    };
    let created = json!({"type": "session.created", "session": {"id": "one", "state_revision": 1, "window_index": 1,
        "history": {"id": "12345678-1234-4321-8901-123456789abc", "number": 4, "resume": false, "retention_days": 14,
            "remaining_items": 0, "last_item_sequence": 6}}});
    let fixture = json!({"name": "item-count", "source": "Client behavior specification", "steps": [
        {"op": "new", "as": "one", "account": "fixture", "target": "offline", "retain": true},
        {"op": "receive", "on": "one", "event": created, "now": 10, "replies": [], "issue": null},
        update(1, 1..4097),
        continuation(json!({"can_resume": true, "items": 4096})),
        update(2, 4097..4098),
        {"op": "check", "on": "one", "tasks": [[1, "Task", "active"], [2, "Task", "active"]], "issue": null},
        continuation(json!({"can_resume": false, "has_task_notes": true})),
    ]});
    let result = call(std::ptr::null_mut(), &json!({"op": "fixtureTranscript", "fixture": fixture}), 0.0);
    assert!(result["ok"].is_array(), "{}", result["message"]);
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
