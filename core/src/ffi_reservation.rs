use std::ffi::c_char;
use std::sync::Mutex;

use crate::ffi_session::{Poisonable, run};
use crate::reservation::{Reservation, call};

pub struct SkydiveReservation(Mutex<Poisonable<Reservation>>);

#[unsafe(no_mangle)]
pub extern "C" fn skydive_reservation_new(enabled: bool) -> *mut SkydiveReservation {
    Box::into_raw(Box::new(SkydiveReservation(Mutex::new(Poisonable::new(Reservation::new(enabled))))))
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_reservation_free(handle: *mut SkydiveReservation) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_reservation_call(
    handle: *const SkydiveReservation,
    request: *const c_char,
) -> *mut c_char {
    let Some(handle) = (unsafe { handle.as_ref() }) else {
        return unsafe { run(std::ptr::null_mut(), request, call) };
    };
    let mut state = handle.0.lock().unwrap_or_else(std::sync::PoisonError::into_inner);
    unsafe { run(&mut *state, request, call) }
}

#[cfg(test)]
#[path = "../tests/reservation/replay.rs"]
mod replay;
