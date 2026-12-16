use std::ffi::c_char;

use crate::application::{Application, call};
use crate::ffi_session::{Poisonable, run};

pub type SkydiveApplication = Poisonable<Application>;

#[unsafe(no_mangle)]
pub extern "C" fn skydive_application_new() -> *mut SkydiveApplication {
    Box::into_raw(Box::default())
}

#[unsafe(no_mangle)]
#[doc = "# Safety\nPass null or the live result of skydive_application_new exactly once."]
pub unsafe extern "C" fn skydive_application_free(handle: *mut SkydiveApplication) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

#[unsafe(no_mangle)]
#[doc = "# Safety\nPass null or an exclusively held live handle and a NUL-terminated UTF-8 request."]
pub unsafe extern "C" fn skydive_application_call(
    handle: *mut SkydiveApplication,
    request: *const c_char,
) -> *mut c_char {
    unsafe { run(handle, request, call) }
}
