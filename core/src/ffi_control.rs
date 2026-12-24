use crate::application::control::{Event, Snapshot, quiet_ns};
use crate::ffi_application::SkydiveApplication;
use crate::ffi_session::{Poisonable, SkydiveNack};
use crate::nack::Activity;

#[unsafe(no_mangle)]
unsafe extern "C" fn skydive_application_control(
    handle: *mut SkydiveApplication,
    generation: u64,
    now_ns: u64,
    events: *const Event,
    count: u32,
    out: *mut Snapshot,
) -> bool {
    if out.is_null() { return false }
    unsafe { out.write(Snapshot::default()) };
    let Some(app) = unsafe { handle.as_mut() }.and_then(Poisonable::live) else { return false };
    let batch = if count == 0 {
        &[]
    } else if events.is_null() {
        return false;
    } else {
        unsafe { std::slice::from_raw_parts(events, count as usize) }
    };
    let Some(state) = app.control_events(generation, now_ns, batch) else { return false };
    unsafe { out.write(state) };
    true
}

#[unsafe(no_mangle)]
unsafe extern "C" fn skydive_control_permits(control: *const Snapshot, revision: u64, now_ns: u64) -> bool {
    unsafe { control.as_ref() }.is_some_and(|state| state.permits(revision, now_ns))
}

#[unsafe(no_mangle)]
unsafe extern "C" fn skydive_control_frame(control: *const Snapshot, captured: i64, resume: i64) -> bool {
    unsafe { control.as_ref() }.is_some_and(|state| state.submit != 0 && captured >= resume)
}

#[unsafe(no_mangle)]
extern "C" fn skydive_control_quiet(ms: f64) -> u64 {
    quiet_ns(ms)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_control_panel(
    intent: u32,
    setup_complete: bool,
    working: bool,
    voice_on: bool,
    voice_starting: bool,
    expanded_visible: bool,
    focused: bool,
    has_draft: bool,
    keep_session: bool,
) -> u32 {
    let active = working || voice_on || voice_starting;
    let editing = setup_complete && expanded_visible && focused;
    match intent {
        1 if !setup_complete => 1,
        1 if working && !keep_session => 4,
        1 if expanded_visible && voice_on => 2,
        1 if expanded_visible => 3,
        1 | 2 => 1,
        3 if setup_complete && expanded_visible && (voice_on || voice_starting) => 2,
        4 if !editing => 1,
        4 if active => 5,
        5 if active && keep_session => 3,
        4 | 5 => 4,
        6 if !editing => 0,
        6 if has_draft => 6,
        6 if active => 7,
        6 => 4,
        7 if !setup_complete || !expanded_visible => 1,
        7 if working => 8,
        7 if active && keep_session => 3,
        7 => 4,
        _ => 0,
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_control_clearance(contact: u32, visible: bool, focused: bool, over: bool) -> u32 {
    let held = contact == 2;
    match (visible, focused) {
        (true, true) if over && contact != 0 => 2,
        (true, false) if over || held => 1,
        _ => 0,
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_control_clearance_ended(held: bool, idle_ms: f64) -> bool {
    const POINTER_SETTLE_MS: f64 = 250.0;
    !held && idle_ms >= POINTER_SETTLE_MS
}

#[unsafe(no_mangle)]
extern "C" fn skydive_control_handback(has_cursor: bool, same_screen: bool, inside: bool) -> u32 {
    if !has_cursor { 1 } else if !same_screen { 2 } else if !inside { 3 } else { 0 }
}

#[unsafe(no_mangle)]
unsafe extern "C" fn skydive_nack_active(handle: *mut SkydiveNack) -> bool {
    unsafe { handle.as_mut() }.and_then(Poisonable::live).is_some_and(|nack| nack.active())
}

#[unsafe(no_mangle)]
unsafe extern "C" fn skydive_nack_record(handle: *mut SkydiveNack, activity: u32, at: i64, quiet: i64) {
    if let Some(nack) = unsafe { handle.as_mut() }.and_then(Poisonable::live)
        && let Some(category) = Activity::ALL.get(activity.wrapping_sub(1) as usize) {
        nack.record(*category, at, quiet);
    }
}
