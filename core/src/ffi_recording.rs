use std::ffi::c_char;

use crate::ffi_session::run;
use crate::recording::call;

#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_recording_call(request: *const c_char) -> *mut c_char {
    unsafe { run::<()>(std::ptr::null_mut(), request, |_, request| call(request)) }
}

#[cfg(test)]
#[path = "../tests/recording/replay.rs"]
mod replay;
