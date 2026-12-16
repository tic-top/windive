//! C ABI for per-frame calls. Declared in `include/SkydiveCore.h`; signatures
//! match the original C core so existing callers (Swift module import,
//! C# `DllImport`, C++ `GpuVideo.cpp`) relink without source changes.
//!
//! The per-frame functions never allocate or panic on valid input; they are
//! cheap enough to call on every frame.
//!
//! The history functions are per event: one JSON request in, one JSON
//! response out (see `history::api` for the request vocabulary). Responses
//! are allocated here and must be released with `skydive_string_free`.

use std::ffi::{CStr, CString, c_char};
use std::os::raw::c_int;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::slice;

use serde_json::{Value, json};

use crate::history::{History, api};
use crate::{cadence::VideoCadence, frame, session};

#[unsafe(no_mangle)]
pub extern "C" fn skydive_batch(initialized: c_int, previous: u64, current: u64) -> c_int {
    session::batch((initialized != 0).then_some(previous), current)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_fresh(latest: i64, interrupted: i64, stamp: i64, now: i64) -> c_int {
    session::fresh(latest, interrupted, stamp, now) as c_int
}

/// # Safety
/// `output` must be null or valid for `capacity` writes; `view` must be null or
/// valid for `view_size` reads.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_frame_prefix(
    output: *mut u8,
    capacity: c_int,
    capture: u64,
    submitted_us: i64,
    display_us: i64,
    view: *const u8,
    view_size: c_int,
) -> c_int {
    if output.is_null() || capacity < frame::PREFIX_CAPACITY as c_int {
        return 0;
    }
    // Only the first PREFIX_CAPACITY bytes are ever written.
    let output = unsafe { slice::from_raw_parts_mut(output, frame::PREFIX_CAPACITY) };
    let view = (!view.is_null() && view_size == 10).then(|| unsafe { slice::from_raw_parts(view, 10) });
    frame::frame_prefix(output, capture, submitted_us, display_us, view) as c_int
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_video_cadence_init(fps: f64, display_fps: f64) -> VideoCadence {
    VideoCadence::new(fps, display_fps)
}

/// # Safety
/// `state` must point to a cadence returned by `skydive_video_cadence_init`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_video_cadence_delay(state: *mut VideoCadence, time: f64, allow_early: bool) -> f64 {
    unsafe { &mut *state }.delay(time, allow_early)
}

/// # Safety
/// `state` must point to a cadence returned by `skydive_video_cadence_init`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_video_cadence_reset(state: *mut VideoCadence) {
    unsafe { &mut *state }.reset()
}

/// Opaque history handle. A panic inside a call poisons it: later calls
/// answer `{"error": "internal"}` instead of touching half-updated state.
pub struct SkydiveHistory {
    history: History,
    poisoned: bool,
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_history_new() -> *mut SkydiveHistory {
    Box::into_raw(Box::new(SkydiveHistory { history: History::new(), poisoned: false }))
}

/// # Safety
/// `handle` must be null or come from `skydive_history_new` and not be freed yet.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_history_free(handle: *mut SkydiveHistory) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

fn response(value: &Value) -> *mut c_char {
    // serde_json escapes every control character, so the text has no NUL.
    CString::new(value.to_string()).map_or(std::ptr::null_mut(), CString::into_raw)
}

/// Runs one UTF-8 JSON request (`history::api`). `handle` may be null for
/// stateless ops. `now` is the caller's wall clock in Unix seconds. Returns a
/// UTF-8 JSON response to release with `skydive_string_free`.
///
/// # Safety
/// `handle` must be null or a live handle used by one thread at a time;
/// `request` must be a NUL-terminated string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_history_call(
    handle: *mut SkydiveHistory,
    request: *const c_char,
    now: f64,
) -> *mut c_char {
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
    let result = catch_unwind(AssertUnwindSafe(|| api::call(handle.as_mut().map(|h| &mut h.history), &request, now)));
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

/// # Safety
/// `text` must be null or a string returned by `skydive_history_call`, freed once.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_string_free(text: *mut c_char) {
    if !text.is_null() {
        drop(unsafe { CString::from_raw(text) });
    }
}
