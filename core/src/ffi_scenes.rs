use crate::ffi_visual::Point;
use crate::visual::canopy::{self, Canopy};
use crate::visual::dock::{self, Dock, Rect};
use crate::visual::flight::{self, Flight, Stage};
use crate::visual::onboarding::{self, Area, Entrance};
use crate::visual::receipt::{self, Layout, Pleat};

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_scene_dock(
    approach: f64,
    tile: f64,
    large: f64,
    magnify: bool,
    pointer: *const Point,
    dock: *mut Dock,
) {
    let pointer = unsafe { pointer.as_ref() }.map(|point| (point.x, point.y));
    unsafe { dock.write(dock::dock(approach, tile, large, magnify, pointer)) };
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_dock_bounce(elapsed: f64, tile: f64, reduce_motion: bool) -> f64 {
    dock::bounce(elapsed, tile, reduce_motion)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_scene_dock_magnify_seconds(dock: *const Dock) -> f64 {
    dock::magnify_seconds(unsafe { &*dock })
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_scene_dock_label_offset(dock: *const Dock, tile: u32) -> f64 {
    dock::label_offset(unsafe { &*dock }, tile as usize)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_scene_dock_label_tail(area: Rect, points: *mut Point) -> f64 {
    for (index, (x, y)) in dock::label_tail(area).into_iter().enumerate() {
        unsafe { points.add(index).write(Point { x, y }) };
    }
    dock::label_radius()
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_flight(elapsed: f64, reduce_motion: bool) -> Flight {
    flight::flight(elapsed, reduce_motion)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_scene_stage(flight: *const Flight, tile: f64) -> Stage {
    flight::stage(unsafe { &*flight }, tile)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_scene_canopy(seconds: f64, wind: f64, lift: f64, inflation: f64, canopy: *mut Canopy) {
    unsafe { canopy.write(canopy::canopy(seconds, wind, lift, inflation)) };
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_receipt_longest(items: u32) -> f64 {
    receipt::longest(items)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_receipt_layout(content: f64, offset: f64, visible: f64) -> Layout {
    receipt::layout(content, offset, visible)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_receipt_folded(remaining: f64, longest: f64, before: f64) -> f64 {
    receipt::folded(remaining, longest, before)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_receipt_seconds(moved: f64) -> f64 {
    receipt::unfold_seconds(moved)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_scene_receipt_pleat(
    index: u32,
    length: f64,
    folded: f64,
    remaining: f64,
    pleat: *mut Pleat,
) -> bool {
    let Some(found) = receipt::pleat(index as usize, length, folded, remaining) else { return false };
    unsafe { pleat.write(found) };
    true
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_entrance(elapsed: f64, delay: f64, reduce_motion: bool) -> Entrance {
    onboarding::entrance(elapsed, delay, reduce_motion)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_buttons(elapsed: f64, appearing: bool, reduce_motion: bool) -> f64 {
    onboarding::buttons(elapsed, appearing, reduce_motion)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_area_height(area: u8) -> f64 {
    onboarding::area_height(Area::from_code(area))
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_words_shown(down: f64) -> f64 {
    onboarding::words_shown(down)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_movie_seconds() -> f64 {
    onboarding::MOVIE_SECONDS
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_words_fade() -> f64 {
    onboarding::WORDS_FADE
}

#[repr(C)]
pub struct Message {
    pub response: f64,
    pub rise: f64,
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_scene_message() -> Message {
    Message { response: onboarding::MESSAGE_RESPONSE, rise: onboarding::MESSAGE_RISE }
}
