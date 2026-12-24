use std::ffi::c_char;
use std::sync::Mutex;

use crate::capture::encoder::{self, EncoderRate};
use crate::capture::follow::Follow;
use crate::capture::microphone::Microphone;
use crate::capture::{Machine, call};
use crate::ffi_session::{Poisonable, run};

pub struct SkydiveMicrophone(Mutex<Poisonable<Microphone>>);
pub struct SkydiveDisplayFollow(Mutex<Poisonable<Follow>>);

unsafe fn step<M: Machine>(machine: Option<&Mutex<Poisonable<M>>>, request: *const c_char) -> *mut c_char {
    let Some(machine) = machine else {
        return unsafe { run(std::ptr::null_mut(), request, call::<M>) };
    };
    let mut state = machine.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
    unsafe { run(&mut *state, request, call::<M>) }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_microphone_new() -> *mut SkydiveMicrophone {
    Box::into_raw(Box::new(SkydiveMicrophone(Mutex::default())))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_microphone_free(handle: *mut SkydiveMicrophone) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_microphone_call(
    handle: *const SkydiveMicrophone,
    request: *const c_char,
) -> *mut c_char {
    unsafe { step(handle.as_ref().map(|handle| &handle.0), request) }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_display_follow_new() -> *mut SkydiveDisplayFollow {
    Box::into_raw(Box::new(SkydiveDisplayFollow(Mutex::default())))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_display_follow_free(handle: *mut SkydiveDisplayFollow) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_display_follow_call(
    handle: *const SkydiveDisplayFollow,
    request: *const c_char,
) -> *mut c_char {
    unsafe { step(handle.as_ref().map(|handle| &handle.0), request) }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_encoder_rate(ceiling: i64, estimate: i64, output: *mut EncoderRate) -> bool {
    let (Some(output), Some(rate)) = (unsafe { output.as_mut() }, encoder::encoder_rate(ceiling, estimate)) else {
        return false;
    };
    *output = rate;
    true
}

#[cfg(test)]
#[path = "../tests/capture/replay.rs"]
mod replay;
