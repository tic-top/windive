//! C ABI for pointer motion (`motion`). Plain values and caller-owned
//! structs, no allocation: the clients call `skydive_motion_step` every 8 ms
//! during a move. Declared in `include/SkydiveCore.h`.

use std::ffi::{CStr, c_char};

use crate::motion::{self, Invalid, Motion, MotionStep, Preset};

/// Preset for a setting value: NULL or "" is the default (balanced), unknown
/// names give -1. Returns 0 deliberate, 1 balanced, 2 fast.
///
/// # Safety
/// `name` must be null or a NUL-terminated string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_motion_preset(name: *const c_char) -> i32 {
    if name.is_null() {
        return Preset::Balanced as i32;
    }
    match unsafe { CStr::from_ptr(name) }.to_str() {
        Ok("") => Preset::Balanced as i32,
        Ok(text) => Preset::named(text).map_or(-1, |preset| preset as i32),
        Err(_) => -1,
    }
}

/// Plans one move into `out`. `has_speed` = false for every JSON
/// `computer.move` (the protocol has no speed field). Returns 0 on success
/// (`out->duration_ns == 0` means a single event at the target), 1 for an
/// invalid speed, 2 for non-finite geometry or an unknown preset.
///
/// # Safety
/// `out` must be valid for one write.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_motion_plan(
    start_x: f64,
    start_y: f64,
    target_x: f64,
    target_y: f64,
    points_per_unit: f64,
    preset: i32,
    has_speed: bool,
    speed: f64,
    holding: bool,
    local: bool,
    out: *mut Motion,
) -> i32 {
    let Some(preset) = Preset::from_raw(preset) else { return 2 };
    let speed = has_speed.then_some(speed);
    match Motion::plan((start_x, start_y), (target_x, target_y), points_per_unit, preset, speed, holding, local) {
        Ok(motion) => {
            if let Some(out) = unsafe { out.as_mut() } {
                *out = motion;
            }
            0
        }
        Err(Invalid::Speed) => 1,
        Err(Invalid::Geometry) => 2,
    }
}

/// Samples the move at `elapsed_ns` since it started and records the deltas
/// reported so far in `motion`.
///
/// # Safety
/// `motion` must come from `skydive_motion_plan`; `out` must be valid for one write.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_motion_step(motion: *mut Motion, elapsed_ns: u64, out: *mut MotionStep) {
    let (Some(motion), Some(out)) = (unsafe { motion.as_mut() }, unsafe { out.as_mut() }) else { return };
    *out = motion.step(elapsed_ns);
}

/// Elapsed nanoseconds to sleep until before the next sample.
///
/// # Safety
/// `motion` must come from `skydive_motion_plan`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_motion_wake(motion: *const Motion, elapsed_ns: u64) -> u64 {
    unsafe { motion.as_ref() }.map_or(elapsed_ns, |motion| motion.wake(elapsed_ns))
}

/// The duration curve alone, for tests: 0 when invalid.
#[unsafe(no_mangle)]
pub extern "C" fn skydive_motion_duration_ns(distance: f64, rate: f64, ordinary: bool, local: bool) -> u64 {
    motion::duration_ns(distance, rate, ordinary, local).unwrap_or(0)
}

/// The easing curves alone, for tests: 0 = exponential, otherwise smoothstep.
#[unsafe(no_mangle)]
pub extern "C" fn skydive_motion_ease(progress: f64, easing: i32) -> f64 {
    if easing == 0 { motion::ease_exponential(progress) } else { motion::ease_smoothstep(progress) }
}
