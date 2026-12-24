//! C ABI of [`annotations`](crate::annotations): one opaque handle per
//! realtime session (`annotations::board::Board`) and one JSON call per
//! event (`annotations::api`). Same conventions as `ffi_commands.rs`.

use std::ffi::{CStr, CString, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};

use serde_json::{Value, json};

use crate::annotations::api;
use crate::annotations::board::Board;

/// The annotations of one session. A panic poisons the handle: every later
/// call answers `{"error": "internal"}`.
pub struct SkydiveAnnotations {
    pub(crate) board: Board,
    pub(crate) poisoned: bool,
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_annotations_new() -> *mut SkydiveAnnotations {
    Box::into_raw(Box::new(SkydiveAnnotations { board: Board::default(), poisoned: false }))
}

/// # Safety
/// `handle` must be null or come from `skydive_annotations_new` and not be freed yet.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_annotations_free(handle: *mut SkydiveAnnotations) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

fn reply(value: &Value) -> *mut c_char {
    CString::new(value.to_string()).map_or(std::ptr::null_mut(), CString::into_raw)
}

/// One JSON request. `handle` may be null for stateless ops. Release the
/// reply with `skydive_string_free`.
///
/// # Safety
/// `handle` must be null or a live handle used by one thread at a time;
/// `request` must be null or a NUL-terminated string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_annotations_call(
    handle: *mut SkydiveAnnotations,
    request: *const c_char,
) -> *mut c_char {
    if request.is_null() {
        return reply(&json!({"error": "badRequest"}));
    }
    let parsed =
        unsafe { CStr::from_ptr(request) }.to_str().ok().and_then(|text| serde_json::from_str::<Value>(text).ok());
    let Some(request) = parsed else { return reply(&json!({"error": "badRequest"})) };
    let mut handle = unsafe { handle.as_mut() };
    if handle.as_ref().is_some_and(|h| h.poisoned) {
        return reply(&json!({"error": "internal"}));
    }
    match catch_unwind(AssertUnwindSafe(|| api::call(handle.as_mut().map(|h| &mut h.board), &request))) {
        Ok(value) => reply(&value),
        Err(_) => {
            if let Some(handle) = handle {
                handle.poisoned = true;
            }
            reply(&json!({"error": "internal"}))
        }
    }
}
