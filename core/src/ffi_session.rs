//! C ABI for session info, the offer and NACK (`session_api`). Same
//! conventions as the history ABI in `ffi.rs`: one NUL-terminated UTF-8 JSON
//! request per call, a JSON reply the caller releases with
//! `skydive_string_free`, and a panic poisons the handle instead of crossing
//! into the host.

use std::ffi::{CStr, CString, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};

use serde_json::{Value, json};

use crate::nack::Nack;
use crate::session_api::{nack_call, session_call};
use crate::session_info::SessionInfo;

pub struct Poisonable<T> {
    value: T,
    poisoned: bool,
}

impl<T> Poisonable<T> {
    pub(crate) fn live(&mut self) -> Option<&mut T> {
        (!self.poisoned).then_some(&mut self.value)
    }
}

impl<T: Default> Default for Poisonable<T> {
    fn default() -> Self {
        Self { value: T::default(), poisoned: false }
    }
}

/// Opaque session-info handle.
pub type SkydiveSession = Poisonable<SessionInfo>;
/// Opaque NACK tracker handle.
pub type SkydiveNack = Poisonable<Nack>;

fn reply(value: &Value) -> *mut c_char {
    // serde_json escapes every control character, so the text has no NUL.
    CString::new(value.to_string()).map_or(std::ptr::null_mut(), CString::into_raw)
}

/// # Safety
/// `handle` must be null or a live handle used by one thread at a time;
/// `request` must be null or a NUL-terminated string.
pub(crate) unsafe fn run<T>(
    handle: *mut Poisonable<T>,
    request: *const c_char,
    call: impl FnOnce(Option<&mut T>, &Value) -> Value,
) -> *mut c_char {
    if request.is_null() {
        return reply(&json!({"error": "badRequest", "message": "null request"}));
    }
    let parsed =
        unsafe { CStr::from_ptr(request) }.to_str().ok().and_then(|text| serde_json::from_str::<Value>(text).ok());
    let Some(request) = parsed else {
        return reply(&json!({"error": "badRequest", "message": "request is not UTF-8 JSON"}));
    };
    let mut handle = unsafe { handle.as_mut() };
    if handle.as_ref().is_some_and(|h| h.poisoned) {
        return reply(&json!({"error": "internal"}));
    }
    match catch_unwind(AssertUnwindSafe(|| call(handle.as_mut().map(|h| &mut h.value), &request))) {
        Ok(value) => reply(&value),
        Err(_) => {
            if let Some(handle) = handle {
                handle.poisoned = true;
            }
            reply(&json!({"error": "internal"}))
        }
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_session_new() -> *mut SkydiveSession {
    Box::into_raw(Box::new(Poisonable { value: SessionInfo::new(), poisoned: false }))
}

/// # Safety
/// `handle` must be null or come from `skydive_session_new` and not be freed yet.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_session_free(handle: *mut SkydiveSession) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

/// Runs one session request (`session_api::session_call`); `handle` may be
/// null for the stateless ops (`offer`, `totals`).
///
/// # Safety
/// See `run`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_session_call(handle: *mut SkydiveSession, request: *const c_char) -> *mut c_char {
    unsafe { run(handle, request, session_call) }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_nack_new() -> *mut SkydiveNack {
    Box::into_raw(Box::new(Poisonable { value: Nack::new(), poisoned: false }))
}

/// # Safety
/// `handle` must be null or come from `skydive_nack_new` and not be freed yet.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_nack_free(handle: *mut SkydiveNack) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

/// Runs one NACK request (`session_api::nack_call`).
///
/// # Safety
/// See `run`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_nack_call(handle: *mut SkydiveNack, request: *const c_char) -> *mut c_char {
    unsafe { run(handle, request, nack_call) }
}
