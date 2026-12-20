use std::ffi::{CStr, CString};
use std::fs;
use std::path::Path;
use std::sync::Barrier;
use std::thread;

use serde_json::Value;

use super::{SkydiveReservation, skydive_reservation_call, skydive_reservation_free, skydive_reservation_new};
use crate::ffi::skydive_string_free;

fn invoke(handle: &SkydiveReservation, request: &CString) -> Value {
    let reply = unsafe { skydive_reservation_call(handle, request.as_ptr()) };
    assert!(!reply.is_null());
    let result = serde_json::from_slice(unsafe { CStr::from_ptr(reply) }.to_bytes());
    unsafe { skydive_string_free(reply) };
    result.unwrap()
}

#[test]
fn reservation_fixtures() {
    let directory = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/reservation");
    let files: Vec<_> = fs::read_dir(directory)
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .filter(|file| file.extension().is_some_and(|ext| ext == "json"))
        .collect();
    assert!(!files.is_empty());
    for file in files {
        let steps: Vec<Value> = serde_json::from_slice(&fs::read(&file).unwrap()).unwrap();
        let raw = skydive_reservation_new();
        let handle = unsafe { raw.as_ref() }.unwrap();
        for (index, step) in steps.iter().enumerate() {
            let request = CString::new(step["request"].to_string()).unwrap();
            let expected = &step["response"];
            if let Some(count) = step["count"].as_u64() {
                let count = usize::try_from(count).unwrap();
                let barrier = &Barrier::new(count);
                let request = &request;
                let replies = thread::scope(|scope| {
                    let calls: Vec<_> = (0..count)
                        .map(|_| {
                            scope.spawn(|| {
                                barrier.wait();
                                invoke(handle, request)
                            })
                        })
                        .collect();
                    calls.into_iter().map(|call| call.join().unwrap()).collect::<Vec<_>>()
                });
                assert_eq!(replies.iter().filter(|reply| *reply == expected).count(), 1, "{file:?} step {index}");
                assert_eq!(
                    replies.iter().filter(|reply| **reply == step["others"]).count(),
                    count - 1,
                    "{file:?} step {index}: {replies:?}"
                );
            } else {
                assert_eq!(&invoke(handle, &request), expected, "{file:?} step {index}");
            }
        }
        unsafe { skydive_reservation_free(raw) };
    }
}
