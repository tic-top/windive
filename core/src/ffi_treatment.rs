use std::ffi::{CStr, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};

use crate::cursor::Vector;
use crate::cursor::treatment::{DART, Effects, Mark, index};

pub struct SkydiveCursorEffects {
    effects: Effects,
    poisoned: bool,
}

fn finite(x: f64, y: f64) -> Option<Vector> {
    (x.is_finite() && y.is_finite()).then_some(Vector { x, y })
}

fn guarded<T: Default>(handle: *mut SkydiveCursorEffects, call: impl FnOnce(&mut Effects) -> T) -> T {
    let Some(handle) = (unsafe { handle.as_mut() }).filter(|handle| !handle.poisoned) else { return T::default() };
    catch_unwind(AssertUnwindSafe(|| call(&mut handle.effects))).unwrap_or_else(|_| {
        handle.poisoned = true;
        T::default()
    })
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_treatment(name: *const c_char) -> u32 {
    let name = if name.is_null() { "" } else { unsafe { CStr::from_ptr(name) }.to_str().unwrap_or("") };
    index(name) as u32
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_dart(out: *mut f64, capacity: u32) -> u32 {
    let values = DART.iter().flat_map(|point| [point.x, point.y]);
    if out.is_null() || (capacity as usize) < DART.len() * 2 {
        return 0;
    }
    for (index, value) in values.enumerate() {
        unsafe { *out.add(index) = value };
    }
    DART.len() as u32
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_cursor_effects_create(x: f64, y: f64) -> *mut SkydiveCursorEffects {
    let Some(at) = finite(x, y) else { return std::ptr::null_mut() };
    Box::into_raw(Box::new(SkydiveCursorEffects { effects: Effects::new(at), poisoned: false }))
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_effects_destroy(handle: *mut SkydiveCursorEffects) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_effects_event(
    handle: *mut SkydiveCursorEffects,
    pressed: bool,
    x: f64,
    y: f64,
    now: f64,
    reduced: bool,
) -> bool {
    let Some(to) = finite(x, y).filter(|_| now.is_finite()) else { return false };
    guarded(handle, |effects| effects.event(pressed, to, now, reduced))
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_effects_marks(
    handle: *mut SkydiveCursorEffects,
    now: f64,
    scale: f64,
    out: *mut Mark,
    capacity: u32,
) -> u32 {
    if out.is_null() || !now.is_finite() || !scale.is_finite() || scale <= 0.0 {
        return 0;
    }
    guarded(handle, |effects| {
        let marks = effects.marks(now, scale);
        let count = marks.len().min(capacity as usize);
        for (index, mark) in marks.iter().take(count).enumerate() {
            unsafe { *out.add(index) = *mark };
        }
        count as u32
    })
}
