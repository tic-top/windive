use std::ffi::c_char;

use crate::diagnostics::{Diagnostics, call};
use crate::ffi_session::{Poisonable, run};

pub type SkydiveDiagnostics = Poisonable<Diagnostics>;

#[unsafe(no_mangle)]
pub extern "C" fn skydive_diagnostics_new() -> *mut SkydiveDiagnostics {
    Box::into_raw(Box::default())
}

#[unsafe(no_mangle)]
#[doc = "# Safety\nPass null or the live result of skydive_diagnostics_new exactly once."]
pub unsafe extern "C" fn skydive_diagnostics_free(handle: *mut SkydiveDiagnostics) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

#[unsafe(no_mangle)]
#[doc = "# Safety\nPass null or an exclusively held live handle and a NUL-terminated UTF-8 request."]
pub unsafe extern "C" fn skydive_diagnostics_call(
    handle: *mut SkydiveDiagnostics,
    request: *const c_char,
) -> *mut c_char {
    unsafe { run(handle, request, call) }
}
