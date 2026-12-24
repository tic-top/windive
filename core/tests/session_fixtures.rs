// The extern "C" constructors cannot be passed directly as FnOnce callbacks.
#![allow(clippy::redundant_closure)]

//! Replays tests/fixtures/session and tests/fixtures/nack (format in
//! tests/fixtures/session/README.md) and ../tests/SessionEvents.json through
//! the C ABI, the same way the Swift probe and the .NET tests do.

use std::collections::HashMap;
use std::ffi::{CStr, CString, c_char};
use std::fs;
use std::path::Path;

use SkydiveCore::ffi::skydive_string_free;
use SkydiveCore::ffi_application::{skydive_application_call, skydive_application_free, skydive_application_new};
use SkydiveCore::ffi_diagnostics::{
    SkydiveDiagnostics, skydive_diagnostics_call, skydive_diagnostics_free, skydive_diagnostics_new,
};
use SkydiveCore::ffi_session::{
    SkydiveNack, SkydiveSession, skydive_nack_call, skydive_nack_free, skydive_nack_new, skydive_session_call,
    skydive_session_free, skydive_session_new,
};
use SkydiveCore::ffi_usage::{skydive_usage_call, skydive_usage_free, skydive_usage_new};
use SkydiveCore::history::fixture::same;
use SkydiveCore::ui::copy;
use serde_json::{Value, json};

fn invoke(request: &Value, call: impl FnOnce(*const c_char) -> *mut c_char) -> Value {
    let request = CString::new(request.to_string()).unwrap();
    let raw = call(request.as_ptr());
    assert!(!raw.is_null());
    let text = unsafe { CStr::from_ptr(raw) }.to_str().unwrap().to_owned();
    unsafe { skydive_string_free(raw) };
    serde_json::from_str(&text).unwrap()
}

fn files(kind: &str) -> Vec<(String, Value)> {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures").join(kind);
    let mut files: Vec<_> = fs::read_dir(&directory)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .filter(|path| path.extension().is_some_and(|ext| ext == "json"))
        .collect();
    files.sort();
    assert!(!files.is_empty(), "no fixtures in {}", directory.display());
    files
        .into_iter()
        .map(|path| {
            (
                path.file_name().unwrap().to_string_lossy().into_owned(),
                serde_json::from_str(&fs::read_to_string(&path).unwrap()).unwrap(),
            )
        })
        .collect()
}

#[test]
fn application_transcripts() {
    let mut reached = std::collections::BTreeSet::new();
    for (name, fixture) in files("application") {
        let handle = skydive_application_new();
        for (index, step) in fixture.as_array().unwrap().iter().enumerate() {
            let reply = invoke(&step["request"], |text| unsafe { skydive_application_call(handle, text) });
            let raw = step["request"]["op"] == "domain" || step["expect"].get("error").is_some();
            let found = if raw { &reply } else { &reply["ok"] };
            for (field, expected) in step["expect"].as_object().unwrap() {
                assert!(found.get(field).is_some_and(|value| same(value, expected)), "{name} step {index}: {reply}");
            }
            if let Some(effects) = found["effects"].as_array() {
                if step["now"].is_number() && effects.contains(&json!("history")) {
                    let request = &step["request"];
                    let receive = json!({
                        "version": 1, "op": "domain", "domain": "history", "now": step["now"],
                        "generation": request["generation"],
                        "request": {
                            "op": "receiveBound", "event": request["event"],
                            "expectedSessionId": request["expectedSessionId"],
                        },
                    });
                    invoke(&receive, |text| unsafe { skydive_application_call(handle, text) });
                }
                reached.extend(effects.iter().map(|effect| effect.as_str().unwrap().to_owned()));
            }
        }
        unsafe { skydive_application_free(handle) };
    }
    let reply = invoke(&json!({"op":"effects", "version":1}), |text| unsafe {
        skydive_application_call(std::ptr::null_mut(), text)
    });
    let declared = reply["ok"].as_array().unwrap().iter().map(|effect| effect.as_str().unwrap().to_owned()).collect();
    assert_eq!(reached, declared);
}

fn replay(kind: &str) -> usize {
    let mut calls = 0;
    for (name, fixture) in files(kind) {
        let mut sessions: HashMap<String, *mut SkydiveSession> = HashMap::new();
        let mut nacks: HashMap<String, *mut SkydiveNack> = HashMap::new();
        let mut diagnostics: HashMap<String, *mut SkydiveDiagnostics> = HashMap::new();
        for (index, step) in fixture["steps"].as_array().unwrap().iter().enumerate() {
            let handle = step["handle"].as_str();
            let request = &step["request"];
            let found = if kind == "session" {
                let handle = handle.map_or(std::ptr::null_mut(), |h| {
                    *sessions.entry(h.into()).or_insert_with(|| skydive_session_new())
                });
                invoke(request, |text| unsafe { skydive_session_call(handle, text) })
            } else if kind == "diagnostics" {
                let handle = handle.map_or(std::ptr::null_mut(), |h| {
                    *diagnostics.entry(h.into()).or_insert_with(|| skydive_diagnostics_new())
                });
                invoke(request, |text| unsafe { skydive_diagnostics_call(handle, text) })
            } else {
                let handle = handle
                    .map_or(std::ptr::null_mut(), |h| *nacks.entry(h.into()).or_insert_with(|| skydive_nack_new()));
                invoke(request, |text| unsafe { skydive_nack_call(handle, text) })
            };
            if request["op"] == "login"
                && let Some(error) = found["error"].as_str()
            {
                let id = format!("notice.{error}");
                assert!(copy::lookup(&id).is_some(), "add {id} to copy.rs");
            }
            assert!(
                same(&found, &step["response"]),
                "{kind}/{name} step {index}:\n  got      {found}\n  expected {}",
                step["response"]
            );
            calls += 1;
        }
        sessions.into_values().for_each(|h| unsafe { skydive_session_free(h) });
        nacks.into_values().for_each(|h| unsafe { skydive_nack_free(h) });
        diagnostics.into_values().for_each(|h| unsafe { skydive_diagnostics_free(h) });
    }
    calls
}

#[test]
fn session_fixtures() {
    assert!(replay("session") > 50);
}

#[test]
fn diagnostics_fixtures() {
    assert!(replay("diagnostics") > 50);
}

fn replay_handles<T>(
    kind: &str,
    new: impl Fn() -> *mut T,
    call: impl Fn(*mut T, *const c_char) -> *mut c_char,
    free: impl Fn(*mut T),
) -> usize {
    let mut calls = 0;
    for (name, fixture) in files(kind) {
        let mut handles: HashMap<String, *mut T> = HashMap::new();
        for (index, step) in fixture["steps"].as_array().unwrap().iter().enumerate() {
            let handle = step["handle"]
                .as_str()
                .map_or(std::ptr::null_mut(), |name| *handles.entry(name.into()).or_insert_with(&new));
            let found = invoke(&step["request"], |text| call(handle, text));
            assert!(
                same(&found, &step["response"]),
                "{kind}/{name} step {index} {}:\n  got      {found}\n  expected {}",
                step["request"],
                step["response"]
            );
            calls += 1;
        }
        handles.into_values().for_each(&free);
    }
    calls
}

#[test]
fn usage_fixtures() {
    let calls = replay_handles(
        "usage",
        || skydive_usage_new(),
        |handle, text| unsafe { skydive_usage_call(handle, text) },
        |handle| unsafe { skydive_usage_free(handle) },
    );
    assert!(calls > 100);
}

#[test]
fn nack_fixtures() {
    assert!(replay("nack") > 40);
}

/// The row format both clients already replayed before the core existed.
#[test]
fn shared_session_events() {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("../tests/SessionEvents.json");
    let rows: Value = serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap();
    let handle = skydive_session_new();
    for (index, row) in rows.as_array().unwrap().iter().enumerate() {
        let found = invoke(&json!({"op": "observe", "event": row["event"]}), |text| unsafe {
            skydive_session_call(handle, text)
        });
        let state = &found["state"];
        assert_eq!(found["ok"].get("type"), row.get("reply"), "row {index}");
        assert_eq!(state["label"], row.get("label").cloned().unwrap_or(Value::Null), "row {index}");
        assert_eq!(state["windowIndex"], 2, "row {index}");
    }
    unsafe { skydive_session_free(handle) };
}
