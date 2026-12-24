
use std::ffi::{CStr, CString, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};

use serde_json::{Value, json};

use crate::tasks::{Store, api};

pub struct SkydiveTasks {
    store: Store,
    poisoned: bool,
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_tasks_new() -> *mut SkydiveTasks {
    Box::into_raw(Box::new(SkydiveTasks { store: Store::default(), poisoned: false }))
}

#[unsafe(no_mangle)]
#[allow(clippy::missing_safety_doc)]
pub unsafe extern "C" fn skydive_tasks_free(handle: *mut SkydiveTasks) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

fn response(value: &Value) -> *mut c_char {
    CString::new(value.to_string()).map_or(std::ptr::null_mut(), CString::into_raw)
}

#[unsafe(no_mangle)]
#[allow(clippy::missing_safety_doc)]
pub unsafe extern "C" fn skydive_tasks_call(
    handle: *mut SkydiveTasks,
    request: *const c_char,
    now: f64,
) -> *mut c_char {
    let text = (!request.is_null()).then(|| unsafe { CStr::from_ptr(request) }.to_bytes());
    let Some(request) = text.and_then(|text| serde_json::from_slice::<Value>(text).ok()) else {
        return response(&json!({"error": "badRequest"}));
    };
    let Some(handle) = (unsafe { handle.as_mut() }) else { return response(&api::call(None, &request, now)) };
    if handle.poisoned {
        return response(&json!({"error": "internal"}));
    }
    match catch_unwind(AssertUnwindSafe(|| api::call(Some(&mut handle.store), &request, now))) {
        Ok(value) => response(&value),
        Err(_) => {
            handle.poisoned = true;
            response(&json!({"error": "internal"}))
        }
    }
}
