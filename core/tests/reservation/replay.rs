use std::ffi::{CStr, CString};
use std::fs;
use std::path::Path;

use serde_json::Value;

use super::{skydive_reservation_call, skydive_reservation_free, skydive_reservation_new};
use crate::ffi::skydive_string_free;

#[test]
fn reservation_fixtures() {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/reservation");
    let mut calls = 0;
    for entry in fs::read_dir(directory).unwrap() {
        let file = entry.unwrap().path();
        let fixture: Value = serde_json::from_slice(&fs::read(&file).unwrap()).unwrap();
        let handle = skydive_reservation_new(fixture["enabled"].as_bool().unwrap());
        for (index, step) in fixture["steps"].as_array().unwrap().iter().enumerate() {
            let request = CString::new(step["request"].to_string()).unwrap();
            let reply = unsafe { skydive_reservation_call(handle, request.as_ptr()) };
            let result: Value = serde_json::from_slice(unsafe { CStr::from_ptr(reply) }.to_bytes()).unwrap();
            unsafe { skydive_string_free(reply) };
            assert_eq!(result, step["response"], "{file:?} step {index}");
            calls += 1;
        }
        unsafe { skydive_reservation_free(handle) };
    }
    assert!(calls > 0);
}
