use std::ffi::c_char;

use crate::usage::{Usage, call};
use crate::ffi_session::{Poisonable, run};

pub type SkydiveUsage = Poisonable<Usage>;

#[unsafe(no_mangle)]
pub extern "C" fn skydive_usage_new() -> *mut SkydiveUsage {
    Box::into_raw(Box::default())
}

#[unsafe(no_mangle)]
#[doc = "# Safety\nPass null or the live result of skydive_usage_new exactly once."]
pub unsafe extern "C" fn skydive_usage_free(handle: *mut SkydiveUsage) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

#[unsafe(no_mangle)]
#[doc = "# Safety\nPass null or an exclusively held live handle and a NUL-terminated UTF-8 request."]
pub unsafe extern "C" fn skydive_usage_call(
    handle: *mut SkydiveUsage,
    request: *const c_char,
) -> *mut c_char {
    unsafe { run(handle, request, call) }
}
