//! Frame layout fixtures (tests/fixtures/frame/offsets.json, format in its
//! README): where the SEI prefix goes in an Annex B access unit, through the
//! C ABI the hosts call. `OpenSkydive --mac-probe` and Tests/WindowsInspection
//! replay the same rows.

use std::fs;
use std::path::Path;

use SkydiveCore::ffi_frame::skydive_frame_prefix_offset;
use serde_json::Value;

fn bytes(hex: &str) -> Vec<u8> {
    let digits: Vec<u8> = hex.bytes().filter(|byte| !byte.is_ascii_whitespace()).collect();
    assert!(digits.len().is_multiple_of(2), "odd hex length: {hex}");
    digits.chunks(2).map(|pair| u8::from_str_radix(std::str::from_utf8(pair).unwrap(), 16).unwrap()).collect()
}

#[test]
fn offsets() {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/frame/offsets.json");
    let fixture: Value = serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap();
    assert_eq!(fixture["version"], 1);
    let cases = fixture["cases"].as_array().unwrap();
    assert!(cases.len() >= 10);
    for case in cases {
        let unit = bytes(case["unit"].as_str().unwrap());
        // A non-NULL pointer even for the empty case, as the README says.
        let found = unsafe { skydive_frame_prefix_offset(unit.as_ptr(), unit.len() as i32) };
        assert_eq!(i64::from(found), case["offset"].as_i64().unwrap(), "{}", case["label"]);
    }
    let marks: Vec<i64> = cases.iter().map(|case| case["offset"].as_i64().unwrap()).collect();
    assert!(marks.contains(&0) && marks.contains(&-1) && marks.iter().any(|&offset| offset > 0));
}
