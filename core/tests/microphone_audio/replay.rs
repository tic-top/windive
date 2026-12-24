use serde_json::Value;

use super::*;

#[test]
fn microphone_audio_fixtures() {
    let cases: Value = serde_json::from_str(include_str!("../fixtures/microphone_audio/cases.json")).unwrap();
    for case in cases["admits"].as_array().unwrap() {
        let [waiting, frames] = ["waiting", "frames"].map(|key| case[key].as_u64().unwrap() as u32);
        assert_eq!(skydive_microphone_admits(waiting, frames), case["admitted"].as_bool().unwrap(), "{case}");
    }
    for case in cases["amplify"].as_array().unwrap() {
        let read = |key: &str| -> Vec<i16> {
            case[key].as_array().unwrap().iter().map(|value| value.as_i64().unwrap() as i16).collect()
        };
        let requested = case["volume"].as_f64().unwrap_or(f64::NAN);
        assert_eq!(skydive_microphone_volume(requested), case["applied"].as_f64().unwrap(), "{case}");
        let mut samples = read("samples");
        unsafe { skydive_microphone_amplify(samples.as_mut_ptr(), samples.len(), requested) };
        assert_eq!(samples, read("expected"), "{case}");
    }
    assert_eq!(skydive_microphone_volume(f64::INFINITY), 1.0);
    unsafe { skydive_microphone_amplify(std::ptr::null_mut(), 4, 2.0) };
}
