//! C ABI of [`commands`](crate::commands): one opaque session handle and one
//! JSON call per event (`commands::api`). Strings returned here are released
//! with `skydive_string_free` from [`ffi`](crate::ffi).

use std::ffi::{CStr, CString, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};

use serde_json::{Value, json};

use crate::commands::{Session, api};

/// The commands of one realtime session. A panic poisons the handle: every
/// later call answers `{"error": "internal"}`.
pub struct SkydiveCommands {
    session: Session,
    poisoned: bool,
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_commands_new() -> *mut SkydiveCommands {
    Box::into_raw(Box::new(SkydiveCommands { session: Session::default(), poisoned: false }))
}

/// # Safety
/// `handle` must be null or come from `skydive_commands_new` and not be freed yet.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_commands_free(handle: *mut SkydiveCommands) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

fn response(value: &Value) -> *mut c_char {
    // serde_json escapes every control character, so the text has no NUL.
    CString::new(value.to_string()).map_or(std::ptr::null_mut(), CString::into_raw)
}

/// Runs one UTF-8 JSON request (`commands::api`). `handle` may be null for
/// stateless ops. Clocks travel inside the request. Returns a UTF-8 JSON
/// response to release with `skydive_string_free`.
///
/// # Safety
/// `handle` must be null or a live handle used by one thread at a time;
/// `request` must be a NUL-terminated string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_commands_call(handle: *mut SkydiveCommands, request: *const c_char) -> *mut c_char {
    if request.is_null() {
        return response(&json!({"error": "badRequest", "message": "null request"}));
    }
    let text = unsafe { CStr::from_ptr(request) }.to_str();
    let Ok(request) = text.map_err(|_| ()).and_then(|t| serde_json::from_str::<Value>(t).map_err(|_| ())) else {
        return response(&json!({"error": "badRequest", "message": "request is not UTF-8 JSON"}));
    };
    let mut handle = unsafe { handle.as_mut() };
    if handle.as_ref().is_some_and(|h| h.poisoned) {
        return response(&json!({"error": "internal"}));
    }
    let result = catch_unwind(AssertUnwindSafe(|| api::call(handle.as_mut().map(|h| &mut h.session), &request)));
    match result {
        Ok(value) => response(&value),
        Err(_) => {
            if let Some(handle) = handle {
                handle.poisoned = true;
            }
            response(&json!({"error": "internal"}))
        }
    }
}
