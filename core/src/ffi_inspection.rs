//! C ABI for inspection (`inspection::api`) plus plain functions for the
//! sizes and mappings the hosts compute per frame or per command. Same JSON
//! conventions as `ffi_session.rs`.

use std::ffi::{CStr, CString, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};

use serde_json::{Value, json};

use crate::inspection::api;
use crate::inspection::geometry::{self, Rect, Size};
use crate::inspection::state::Inspection;

pub struct SkydiveInspection {
    inspection: Inspection,
    poisoned: bool,
}

fn reply(value: &Value) -> *mut c_char {
    CString::new(value.to_string()).map_or(std::ptr::null_mut(), CString::into_raw)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_inspection_new() -> *mut SkydiveInspection {
    Box::into_raw(Box::new(SkydiveInspection { inspection: Inspection::new(), poisoned: false }))
}

/// # Safety
/// `handle` must be null or come from `skydive_inspection_new` and not be freed yet.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_inspection_free(handle: *mut SkydiveInspection) {
    if !handle.is_null() {
        drop(unsafe { Box::from_raw(handle) });
    }
}

/// One JSON request; `handle` NULL for the stateless ops. Release the reply
/// with `skydive_string_free`.
///
/// # Safety
/// `handle` must be null or a live handle used by one thread at a time;
/// `request` must be null or a NUL-terminated string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_inspection_call(handle: *mut SkydiveInspection, request: *const c_char) -> *mut c_char {
    if request.is_null() {
        return reply(&json!({"error": "badRequest"}));
    }
    let parsed =
        unsafe { CStr::from_ptr(request) }.to_str().ok().and_then(|text| serde_json::from_str::<Value>(text).ok());
    let Some(request) = parsed else { return reply(&json!({"error": "badRequest"})) };
    let mut handle = unsafe { handle.as_mut() };
    if handle.as_ref().is_some_and(|h| h.poisoned) {
        return reply(&json!({"error": "internal"}));
    }
    match catch_unwind(AssertUnwindSafe(|| api::call(handle.as_mut().map(|h| &mut h.inspection), &request))) {
        Ok(value) => reply(&value),
        Err(_) => {
            if let Some(handle) = handle {
                handle.poisoned = true;
            }
            reply(&json!({"error": "internal"}))
        }
    }
}

/// Ordinary video size; zero size when the input is invalid.
#[unsafe(no_mangle)]
pub extern "C" fn skydive_video_size(points: Size, native: Size, strip: f64) -> Size {
    geometry::video_size(points, native, strip).unwrap_or(Size::ZERO)
}

/// Detail size; `active`/`composite` zero without several displays. Zero
/// size when the input is invalid.
#[unsafe(no_mangle)]
pub extern "C" fn skydive_detail_size(points: Size, native: Size, active: Size, composite: Size) -> Size {
    let multi = (active != Size::ZERO || composite != Size::ZERO).then_some((active, composite));
    geometry::detail_size(points, native, multi).unwrap_or(Size::ZERO)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_fit_size(native: Size, budget: i64, extra: Size) -> Size {
    geometry::fit(native, budget, extra)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_edge_size(native: Size) -> Size {
    geometry::edge_size(native)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_strip_size(base: Size, strip: f64) -> Size {
    geometry::strip_size(base, strip)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_stream_size(base: Size, points: Size, native: Size, extra: Size) -> Size {
    geometry::stream_size(base, points, native, extra)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_size_blocks(size: Size, extra: Size) -> i64 {
    geometry::blocks(size, extra)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_target_bitrate(pixels: i64, fps: f64, scale: f64) -> i64 {
    geometry::target_bitrate(pixels, fps, scale)
}

/// NTP nanoseconds to milliseconds; writes the 32.32 fixed point to `fixed`
/// when it is not null.
///
/// # Safety
/// `fixed` must be null or valid for one write.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_capture_time(ntp_ns: u64, fixed: *mut u64) -> i64 {
    let (point, milliseconds) = geometry::capture_time(ntp_ns);
    if let Some(fixed) = unsafe { fixed.as_mut() } {
        *fixed = point;
    }
    milliseconds
}

/// The capture time (NTP ms) an RTP timestamp stands for, 0 when it does not match.
#[unsafe(no_mangle)]
pub extern "C" fn skydive_encoder_ntp(rtp: u32, capture_ntp: i64) -> i64 {
    geometry::encoder_ntp(rtp, capture_ntp).unwrap_or(0)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_map_pixel(value: f64, source: f64, destination: f64) -> f64 {
    geometry::pixel(value, source, destination)
}

/// Screen position of the centre of frame pixel (x, y) on a display at
/// `bounds` = {x, y, width, height}. Returns false when out of range.
///
/// # Safety
/// `bounds` must point to 4 doubles; `out` must be valid for 2 writes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_frame_to_screen(
    x: i64,
    y: i64,
    width: i64,
    height: i64,
    bounds: *const f64,
    out: *mut f64,
) -> bool {
    if bounds.is_null() || out.is_null() {
        return false;
    }
    let edges = unsafe { std::slice::from_raw_parts(bounds, 4) };
    let rect = Rect { x: edges[0], y: edges[1], width: edges[2], height: edges[3] };
    let Some((px, py)) = geometry::frame_to_screen(x, y, width, height, rect) else { return false };
    let out = unsafe { std::slice::from_raw_parts_mut(out, 2) };
    out[0] = px;
    out[1] = py;
    true
}

/// Frame pixel under screen position (px, py); `clamped` picks the nearest
/// edge pixel outside the display. Returns false when there is none.
///
/// # Safety
/// `bounds` must point to 4 doubles; `out` must be valid for 2 writes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_screen_to_frame(
    px: f64,
    py: f64,
    width: i64,
    height: i64,
    bounds: *const f64,
    clamped: bool,
    out: *mut i64,
) -> bool {
    if bounds.is_null() || out.is_null() {
        return false;
    }
    let edges = unsafe { std::slice::from_raw_parts(bounds, 4) };
    let rect = Rect { x: edges[0], y: edges[1], width: edges[2], height: edges[3] };
    let Some((x, y)) = geometry::screen_to_frame(px, py, width, height, rect, clamped) else { return false };
    let out = unsafe { std::slice::from_raw_parts_mut(out, 2) };
    out[0] = x;
    out[1] = y;
    true
}
