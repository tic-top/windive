use crate::visual::arrow;
use crate::visual::blossom::{self, Wall};
use crate::visual::keyboard::{self, Key, KeyLook};
use crate::visual::onboarding::{self, Capsule, Content, Phase, Spring, Timings};
use crate::visual::sky::{self, Sky};
use crate::visual::stopping::{self, Stopping};

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Point {
    pub x: f64,
    pub y: f64,
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_visual_sky(progress: f64, sky: *mut Sky) {
    unsafe { sky.write(sky::sky(progress)) };
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_glow(distance: f64) -> f64 {
    sky::glow_strength(distance)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_timings() -> Timings {
    onboarding::TIMINGS
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_content(phase: u8, returning: bool, height: f64, reduce_motion: bool) -> Content {
    onboarding::content(Phase::from_code(phase), returning, height, reduce_motion)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_content_spring(phase: u8, returning: bool, reduce_motion: bool) -> Spring {
    onboarding::content_spring(Phase::from_code(phase), returning, reduce_motion)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_settle(response: f64, elapsed: f64) -> f64 {
    onboarding::settle(response, elapsed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_checkmark(index: u32) -> Point {
    let (x, y) = onboarding::checkmark(index as usize);
    Point { x, y }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_visual_arrow_aim(right: f64, up: f64, rotation: *mut f64) -> bool {
    let Some(aimed) = arrow::aim(right, up) else { return false };
    unsafe { rotation.write(aimed) };
    true
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_arrow_turned(elapsed: f64) -> f64 {
    arrow::turned(elapsed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_capsule(prominent: bool, enabled: bool, pressed: bool) -> Capsule {
    onboarding::capsule(prominent, enabled, pressed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_key_count() -> u32 {
    keyboard::KEYS.len() as u32
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_visual_key(index: u32, key: *mut Key) -> bool {
    let Some(found) = keyboard::KEYS.get(index as usize) else { return false };
    unsafe { key.write(*found) };
    true
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_modifier_down(code: u16, flags: u64) -> i8 {
    keyboard::modifier_down(code, flags).map_or(-1, i8::from)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_key_look(hinted: bool, pressed: bool) -> KeyLook {
    keyboard::look(hinted, pressed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_hint_shown(seconds: f64, reduce_motion: bool) -> bool {
    keyboard::hint_shown(seconds, reduce_motion)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_stopping(seconds: f64, reduce_motion: bool) -> Stopping {
    stopping::stopping(seconds, reduce_motion)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_blossom_reset(wall: *mut Wall) {
    unsafe { wall.write(Wall::default()) };
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_blossom_touch(wall: *mut Wall, touching: bool, x: f64, y: f64, entering: bool) {
    unsafe { &mut *wall }.touch(touching.then_some((x, y)), entering);
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_blossom_advance(wall: *mut Wall, seconds: f64, reduce_motion: bool) {
    let wall = unsafe { &mut *wall };
    if reduce_motion { wall.settle() } else { wall.advance(seconds) }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_blossom_contour(
    wall: *const Wall,
    width: f64,
    height: f64,
    rotation: f64,
    points: *mut Point,
    capacity: u32,
) -> u32 {
    let count = blossom::contour_points(width, height);
    if count <= capacity as usize {
        let wall = unsafe { &*wall };
        for index in 0..count {
            let (x, y) = blossom::contour_point(wall, width, height, rotation, index);
            unsafe { points.add(index).write(Point { x, y }) };
        }
    }
    count as u32
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_key_of_scan(scan: u32, extended: bool) -> i32 {
    keyboard::code_of_scan(scan, extended).map_or(-1, i32::from)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_visual_key_moved(response: f64, elapsed: f64) -> f64 {
    keyboard::moved(response, elapsed)
}
