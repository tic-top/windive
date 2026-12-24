#![allow(clippy::redundant_closure)]

use std::ffi::{CStr, CString};
use std::fs;
use std::path::Path;

use SkydiveCore::ffi::skydive_string_free;
use SkydiveCore::ffi_tasks::{SkydiveTasks, skydive_tasks_call, skydive_tasks_free, skydive_tasks_new};
use SkydiveCore::history::json::base64_decode;
use serde_json::{Map, Value, json};

struct Host {
    handle: *mut SkydiveTasks,
    rows: Map<String, Value>,
    blobs: Map<String, Value>,
}

impl Host {
    fn call(&self, request: &Value, now: f64) -> Value {
        let request = CString::new(request.to_string()).unwrap();
        let raw = unsafe { skydive_tasks_call(self.handle, request.as_ptr(), now) };
        let text = unsafe { CStr::from_ptr(raw) }.to_str().unwrap().to_owned();
        unsafe { skydive_string_free(raw) };
        serde_json::from_str(&text).unwrap()
    }

    fn persist(&mut self, change: &Value) {
        assert_eq!(self.rows.get("state").unwrap_or(&Value::Null), &change["expect"]);
        for (key, value) in change["put"].as_object().unwrap() {
            self.rows.insert(key.clone(), value.clone());
        }
        for key in change["delete"].as_array().unwrap() {
            assert!(self.rows.remove(key.as_str().unwrap()).is_some(), "{key}");
        }
        for (key, value) in change["blobs"].as_object().unwrap() {
            self.blobs.insert(key.clone(), value.clone());
        }
        for key in change["deleteBlobs"].as_array().unwrap() {
            assert!(self.blobs.remove(key.as_str().unwrap()).is_some(), "{key}");
        }
    }
}

fn expand(value: &Value) -> Value {
    match value {
        Value::Object(object) => {
            if let Some(spec) = object.get("$repeat").and_then(Value::as_array) {
                return spec[0].as_str().unwrap().repeat(spec[1].as_u64().unwrap() as usize).into();
            }
            if let Some(parts) = object.get("$join").and_then(Value::as_array) {
                return parts.iter().map(|part| expand(part).as_str().unwrap().to_owned()).collect::<String>().into();
            }
            object.iter().map(|(key, value)| (key.clone(), expand(value))).collect::<Map<_, _>>().into()
        }
        Value::Array(items) => items.iter().map(expand).collect(),
        _ => value.clone(),
    }
}

fn covers(expected: &Value, found: &Value) -> bool {
    match (expected, found) {
        (Value::Object(expected), Value::Object(found)) => {
            expected.iter().all(|(key, value)| covers(value, found.get(key).unwrap_or(&Value::Null)))
        }
        (Value::Array(expected), Value::Array(found)) => {
            expected.len() == found.len() && expected.iter().zip(found).all(|(a, b)| covers(a, b))
        }
        (Value::Number(expected), Value::Number(found)) => expected.as_f64() == found.as_f64(),
        _ => expected == found,
    }
}

fn page(replies: &Value) -> Value {
    let bytes: Vec<u8> =
        replies.as_array().unwrap().iter().flat_map(|reply| base64_decode(reply["data"].as_str().unwrap()).unwrap()).collect();
    serde_json::from_slice(&bytes).unwrap()
}

fn replay(label: &str, case: &Value) {
    let mut host = Host { handle: skydive_tasks_new(), rows: Map::new(), blobs: Map::new() };
    for (index, step) in case["steps"].as_array().unwrap().iter().enumerate() {
        let label = format!("{label}/{} step {index}", case["name"].as_str().unwrap());
        let now = step["now"].as_f64().unwrap_or(1_000_000_000.0);
        let mut request = expand(&step["request"]);
        if request["op"] == "load" {
            request["rows"] = host.rows.clone().into();
        }
        let response = host.call(&request, now);
        for key in ["ok", "error", "replies", "state"] {
            if let Some(expected) = step.get(key) {
                let expected = expand(expected);
                assert!(covers(&expected, &response[key]), "{label} {key}\nexpected {expected}\nfound {}", response[key]);
            }
        }
        if step.get("error").is_none() {
            assert_eq!(response.get("error"), None, "{label}");
        }
        if let Some(expected) = step.get("page") {
            let found = page(&response["replies"]);
            assert!(covers(&expand(expected), &found), "{label} page\nexpected {expected}\nfound {found}");
        }
        if let Some(change) = response.get("persist").filter(|change| !change.is_null()) {
            let committed = step["commit"].as_bool().unwrap_or(true);
            if committed {
                host.persist(change);
            }
            let settled = host.call(&json!({"op": "settle", "committed": committed}), now);
            if let Some(expected) = step.get("settled") {
                let expected = expand(expected);
                assert!(
                    covers(&expected, &settled["replies"]),
                    "{label} settled\nexpected {expected}\nfound {}",
                    settled["replies"]
                );
            }
        } else {
            assert!(step.get("settled").is_none(), "{label}: settled expected without a write");
        }
        for (key, expected) in step["rows"].as_object().into_iter().flatten() {
            let found = host.rows.get(key).map_or(Value::Null, |text| serde_json::from_str(text.as_str().unwrap()).unwrap());
            assert!(covers(&expand(expected), &found), "{label} row {key}\nexpected {expected}\nfound {found}");
        }
        if let Some(expected) = step.get("blobs") {
            let found: Vec<&String> = host.blobs.keys().collect();
            assert_eq!(expected, &json!(found), "{label} blobs");
        }
    }
    unsafe { skydive_tasks_free(host.handle) };
}

#[test]
fn storage_contract_known_answer() {
    let fixture: Value = serde_json::from_str(include_str!("fixtures/tasks/storage-format/known-answer.json")).unwrap();
    let host = Host { handle: std::ptr::null_mut(), rows: Map::new(), blobs: Map::new() };
    let request = json!({"op": "storage", "account": fixture["account"], "target": fixture["target"]});
    assert_eq!(host.call(&request, 0.0)["ok"], fixture["contract"]);
}

#[test]
fn tasks_fixtures() {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/tasks");
    let mut files: Vec<_> = fs::read_dir(directory).unwrap().map(|entry| entry.unwrap().path()).collect();
    files.sort();
    let mut count = 0;
    let mut failed = Vec::new();
    for path in files.iter().filter(|path| path.extension().is_some_and(|extension| extension == "json")) {
        let fixture: Value = serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap();
        for case in fixture["cases"].as_array().unwrap() {
            let label = path.file_stem().unwrap().to_string_lossy();
            if std::panic::catch_unwind(|| replay(&label, case)).is_err() {
                failed.push(format!("{label}/{}", case["name"].as_str().unwrap()));
            }
            count += 1;
        }
    }
    assert!(failed.is_empty(), "failed cases: {}", failed.join(" "));
    assert!(count >= 20, "{count}");
}

#[test]
fn stored_tasks_drive_the_history_view() {
    use SkydiveCore::history::{History, api};
    let mut history = History::with_owner(Some("account"), "target", true);
    let shown = json!([{"id": 2, "title": "Two", "state": "done"}, {"id": 9, "title": "Nine", "state": "active"}]);
    let reply = api::call(Some(&mut history), &json!({"op": "showStored", "tasks": shown}), 1.0);
    assert_eq!(reply["state"]["tasks"], shown);
    let created = json!({"type": "session.created", "session": {"id": "s", "state_revision": 5, "window_index": 0,
        "history": {"id": "any", "number": 2, "resume": true, "retention_days": 30, "remaining_items": 9}}});
    let reply = api::call(Some(&mut history), &json!({"op": "receive", "event": created}), 1.0);
    assert_eq!(reply["ok"], json!([]));
    let update = json!({"type": "memory.update", "update": {"update_id": "u", "base_revision": 0}});
    let reply = api::call(Some(&mut history), &json!({"op": "receive", "event": update}), 1.0);
    assert_eq!((&reply["ok"], &reply["state"]["lastIssue"], &reply["state"]["tasks"]), (&json!([]), &Value::Null, &shown));
    let request = json!({"op": "makeContinuation", "account": "account", "target": "target"});
    assert_eq!(api::call(Some(&mut history), &request, 1.0)["ok"], Value::Null);
    let other = json!({"op": "receiveBound", "expectedSessionId": "expected", "event": created});
    let mut history = History::new();
    api::call(Some(&mut history), &json!({"op": "showStored", "tasks": []}), 1.0);
    assert_eq!(api::call(Some(&mut history), &other, 1.0)["error"], "sessionMismatch");
}

#[test]
fn history_events_stay_within_64_kib() {
    use SkydiveCore::history::api;
    let encode = |kind: &str, size: usize| {
        let reply = json!({"type": kind, "data": "a".repeat(size)});
        api::call(None, &json!({"op": "encodeReply", "eventId": "e", "reply": reply}), 1.0)
    };
    for kind in ["memory.history.page", "memory.history.stream", "memory.attachment.chunk", "memory.attachment.request", "memory.attachment.unavailable"] {
        let empty = encode(kind, 0)["ok"].as_str().unwrap().len();
        assert_eq!(encode(kind, 65_536 - empty)["ok"].as_str().unwrap().len(), 65_536, "{kind}");
        assert_eq!(encode(kind, 65_537 - empty)["error"], "invalidRequest", "{kind}");
    }
}

#[test]
fn an_update_during_a_pending_acknowledgement_is_refused_as_overlapping() {
    let host = Host { handle: skydive_tasks_new(), rows: Map::new(), blobs: Map::new() };
    let now = 1_000_000_000.0;
    host.call(&json!({"op": "begin", "epoch": "e1", "pid": 7, "process": "p-e1", "otherWriterAlive": false, "updateId": "prune-e1"}), now);
    host.call(&json!({"op": "settle", "committed": true}), now);
    host.call(&json!({"op": "claim", "allowResume": true, "sessionId": "00000001-0000-4000-8000-000000000000"}), now);
    host.call(&json!({"op": "settle", "committed": true}), now);
    let update = |id: &str, base: i64| {
        json!({"op": "receive", "transferId": "t1", "event": {"type": "memory.update", "event_id": "e", "update": {
            "update_id": id, "base_revision": base, "next_task_id": 2,
            "upsert_tasks": [{"id": 1, "title": "T", "request": "r", "source": "typed", "state": "active", "hidden": false, "created": 999999001}],
            "delete_task_ids": [], "upsert_files": [], "delete_file_ids": [], "upsert_items": [], "delete_item_ids": []}}})
    };
    let first = host.call(&update("u1", 0), now);
    assert_eq!(first["settles"], true);
    assert_eq!(first["state"]["holding"], true);
    let second = host.call(&update("u2", 1), now);
    assert_eq!(second["error"], "overlappingUpdate");
    unsafe { skydive_tasks_free(host.handle) };
}
