use std::ffi::{CStr, CString};
use std::fs;
use std::path::Path;

use SkydiveCore::ffi::skydive_string_free;
use SkydiveCore::ffi_settings::skydive_settings_call;
use SkydiveCore::history::fixture::same;
use serde_json::{Value, json};

fn call(request: &Value) -> Value {
    let request = CString::new(request.to_string()).unwrap();
    unsafe {
        let raw = skydive_settings_call(request.as_ptr());
        assert!(!raw.is_null());
        let reply = serde_json::from_slice(CStr::from_ptr(raw).to_bytes()).unwrap();
        skydive_string_free(raw);
        reply
    }
}

fn replay(name: &str) -> usize {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join(format!("tests/fixtures/settings/{name}.json"));
    let fixture: Value = serde_json::from_slice(&fs::read(path).unwrap()).unwrap();
    let result = call(&json!({"op": "fixtureTranscript", "fixture": fixture}));
    let transcript = result["ok"].as_array().unwrap_or_else(|| panic!("{name}: {}", result["message"]));
    for (index, entry) in transcript.iter().enumerate() {
        assert!(same(&call(&entry["request"]), &entry["response"]), "{name} call {index}: replay differs");
    }
    transcript.len()
}

#[test]
fn settings_store_follows_the_official_keys() {
    assert!(replay("store") >= 35);
}

#[test]
fn settings_shortcuts_follow_the_official_checks() {
    assert!(replay("shortcuts") >= 30);
}

#[test]
fn settings_credentials_refresh_only_near_expiry() {
    assert!(replay("credentials") >= 20);
}

#[test]
fn settings_login_accepts_only_the_official_page() {
    assert!(replay("login") >= 20);
}
