use crate::cursor::Vector;
use crate::cursor::dock::{self, Mode};
use crate::cursor::follow::{Docked, Follower};
use crate::ffi_cursor::{SkydiveCursor, SkydiveCursorDot, SkydiveCursorFrame, encoded, finite, guarded};

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveCursorNest {
    pub shown: f64,
    pub turn: f64,
    pub shadow: f64,
    pub contact_x: f64,
    pub contact_y: f64,
    pub touching: bool,
    pub entering: bool,
    pub arrived: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveCursorVeil {
    pub start: f64,
    pub middle: f64,
    pub end: f64,
    pub ghost: f64,
}

impl From<&Docked> for SkydiveCursorNest {
    fn from(docked: &Docked) -> Self {
        let nested = &docked.nested;
        let contact = nested.contact.unwrap_or_default();
        Self {
            shown: nested.shown,
            turn: nested.turn,
            shadow: nested.shadow,
            contact_x: contact.x,
            contact_y: contact.y,
            touching: nested.contact.is_some(),
            entering: nested.entering,
            arrived: docked.arrived,
        }
    }
}

fn berth(x: f64, y: f64) -> Option<Vector> {
    finite(x, y).map(dock::berth)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_cursor_veil(shown: f64, solid: bool) -> SkydiveCursorVeil {
    let [start, middle, end] = dock::veil(if shown.is_finite() { shown } else { 1.0 }, solid);
    SkydiveCursorVeil { start, middle, end, ghost: dock::GHOST_OPACITY }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_cursor_leave_dock(center_x: f64, center_y: f64, now: f64) -> *mut SkydiveCursor {
    let Some(dock) = berth(center_x, center_y).filter(|_| now.is_finite()) else { return std::ptr::null_mut() };
    SkydiveCursor::boxed(Follower::leaving(dock, now))
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_enter_dock(
    handle: *mut SkydiveCursor,
    center_x: f64,
    center_y: f64,
    now: f64,
) -> bool {
    let Some(dock) = berth(center_x, center_y).filter(|_| now.is_finite()) else { return false };
    guarded(handle, |follower| follower.arrive(dock, now))
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_docked_frame(
    handle: *mut SkydiveCursor,
    now: f64,
    blossom: bool,
    center: *const f64,
    out: *mut SkydiveCursorFrame,
    trail: *mut SkydiveCursorDot,
    trail_capacity: u32,
    ripples: *mut SkydiveCursorDot,
    ripple_capacity: u32,
    nest: *mut SkydiveCursorNest,
) -> bool {
    if out.is_null() || nest.is_null() || !now.is_finite() {
        return false;
    }
    let dock = unsafe { center.cast::<[f64; 2]>().as_ref() }.and_then(|[x, y]| berth(*x, *y));
    guarded(handle, |follower| {
        let docked = follower.docked_frame(now, blossom, dock);
        unsafe {
            *out = encoded(&docked.frame, trail, trail_capacity, ripples, ripple_capacity);
            *nest = SkydiveCursorNest::from(&docked);
        }
        true
    })
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_cursor_rest_seconds(mode: u8) -> f64 {
    dock::rests_after(Mode::from(mode)).unwrap_or(f64::INFINITY)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_cursor_yields(
    mode: u8,
    x: f64,
    y: f64,
    before_x: f64,
    before_y: f64,
    user_x: f64,
    user_y: f64,
) -> bool {
    let vector = |x, y| Vector { x, y };
    dock::yields(Mode::from(mode), vector(x, y), vector(before_x, before_y), vector(user_x, user_y))
}
