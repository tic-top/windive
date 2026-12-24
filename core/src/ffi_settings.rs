use std::ffi::{CStr, CString, c_char};
use std::panic::catch_unwind;

use serde_json::{Value, json};

use crate::settings;

#[unsafe(no_mangle)]
#[allow(clippy::missing_safety_doc)]
pub unsafe extern "C" fn skydive_settings_call(request: *const c_char) -> *mut c_char {
    let text = (!request.is_null()).then(|| unsafe { CStr::from_ptr(request) }.to_str().ok()).flatten();
    let reply = match text.and_then(|text| serde_json::from_str::<Value>(text).ok()) {
        Some(request) => catch_unwind(|| settings::call(&request)).unwrap_or_else(|_| json!({"error": "internal"})),
        None => json!({"error": "badRequest", "message": "request is not UTF-8 JSON"}),
    };
    CString::new(reply.to_string()).map_or(std::ptr::null_mut(), CString::into_raw)
}
