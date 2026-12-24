//! C ABI for the multi-display layout, SVIEW and the cursor overlay
//! (`display`); frame sizes are in `ffi_inspection`. The hosts call the plain
//! functions (plain values and caller-owned arrays, no allocation across the
//! boundary); `skydive_display_call` runs the same code through JSON for the
//! shared fixtures (`display::api`). Declared in `include/SkydiveCore.h`.

use std::ffi::{CStr, CString, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::slice;

use serde_json::{Value, json};

use crate::display::{self, Command, Layout, Preview, Rect, Route, Size, View};

/// The thumbnail preview of one session (`DisplayPointer`).
pub struct SkydiveDisplay {
    preview: Preview,
    poisoned: bool,
}

fn reply(value: &Value) -> *mut c_char {
    CString::new(value.to_string()).map_or(std::ptr::null_mut(), CString::into_raw)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_display_new() -> *mut SkydiveDisplay {
    Box::into_raw(Box::new(SkydiveDisplay { preview: Preview::default(), poisoned: false }))
}

/// # Safety
/// `handle` must be null or come from `skydive_display_new` and not be freed yet.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_display_free(handle: *mut SkydiveDisplay) {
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
pub unsafe extern "C" fn skydive_display_call(handle: *mut SkydiveDisplay, request: *const c_char) -> *mut c_char {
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
    match catch_unwind(AssertUnwindSafe(|| display::api::call(handle.as_mut().map(|h| &mut h.preview), &request))) {
        Ok(value) => reply(&value),
        Err(_) => {
            if let Some(handle) = handle {
                handle.poisoned = true;
            }
            reply(&json!({"error": "internal"}))
        }
    }
}

/// Writes `value` (or `fallback`) when `output` is not null; true when `value` was present.
///
/// # Safety
/// `output` must be null or valid for one write.
unsafe fn store<T>(output: *mut T, value: Option<T>, fallback: T) -> bool {
    let found = value.is_some();
    if let Some(output) = unsafe { output.as_mut() } {
        *output = value.unwrap_or(fallback);
    }
    found
}

/// # Safety
/// `pointer` and `count` describe a readable array; a null pointer or a negative count is empty.
unsafe fn rects<'a>(pointer: *const Rect, count: i32) -> &'a [Rect] {
    if pointer.is_null() || count <= 0 { &[] } else { unsafe { slice::from_raw_parts(pointer, count as usize) } }
}

/// Returns 0 and fills `layout` and `count` tiles, or the `display::LayoutError` code.
///
/// # Safety
/// `displays` must be readable and `tiles` writable for `count` rects; `layout` valid for one write.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_display_layout(
    active_width: i64,
    active_height: i64,
    active_bounds: Rect,
    displays: *const Rect,
    count: i32,
    strip: i64,
    layout: *mut Layout,
    tiles: *mut Rect,
) -> i32 {
    let list = unsafe { rects(displays, count) };
    match display::layout(active_width, active_height, active_bounds, list, strip) {
        Ok((value, rectangles)) => {
            if layout.is_null() || tiles.is_null() {
                return display::LayoutError::Arrange as i32;
            }
            unsafe {
                *layout = value;
                slice::from_raw_parts_mut(tiles, rectangles.len()).copy_from_slice(&rectangles);
            }
            0
        }
        Err(error) => error as i32,
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_display_outline(tile: Rect) -> f64 {
    display::outline(tile)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_display_fit(tile: Rect, width: f64, height: f64) -> Rect {
    display::fit(tile, width, height)
}

/// # Safety
/// `layout` null or valid with `tiles` readable for `layout.count` rects.
unsafe fn arranged<'a>(layout: *const Layout, tiles: *const Rect) -> Option<(&'a Layout, &'a [Rect])> {
    let layout = unsafe { layout.as_ref() }?;
    if tiles.is_null() {
        return None;
    }
    Some((layout, unsafe { rects(tiles, layout.count) }))
}

/// -2 outside, -1 active area, otherwise the tile index.
///
/// # Safety
/// See `arranged`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_display_hit(layout: *const Layout, tiles: *const Rect, x: i64, y: i64) -> i32 {
    match unsafe { arranged(layout, tiles) } {
        Some((layout, tiles)) => display::hit(layout, tiles, x, y).code(),
        None => -2,
    }
}

/// # Safety
/// Both layouts as in `arranged`; outputs null or valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_display_remap(
    detail: *const Layout,
    detail_tiles: *const Rect,
    video: *const Layout,
    video_tiles: *const Rect,
    x: i64,
    y: i64,
    out_x: *mut i64,
    out_y: *mut i64,
) -> bool {
    let (Some(detail), Some(video)) =
        (unsafe { arranged(detail, detail_tiles) }, unsafe { arranged(video, video_tiles) })
    else {
        return false;
    };
    let point = display::remap(detail.0, detail.1, video.0, video.1, x, y);
    unsafe { store(out_x, point.map(|p| p.0), 0) };
    unsafe { store(out_y, point.map(|p| p.1), 0) }
}

/// # Safety
/// `displays` readable for `count` rects; `output` null or valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_display_view(
    displays: *const Rect,
    count: i32,
    active_index: i64,
    has_pointer: bool,
    x: f64,
    y: f64,
    output: *mut View,
) -> bool {
    let list = unsafe { rects(displays, count) };
    let value =
        usize::try_from(active_index).ok().and_then(|index| display::view(list, index, has_pointer.then_some((x, y))));
    unsafe { store(output, value, View::default()) }
}

/// Writes the 10-byte SVIEW v1 payload and returns 1, or 0 when `view` is not 1...255.
///
/// # Safety
/// `output` must be valid for 10 writes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_display_view_payload(
    view: i64,
    has_cursor: bool,
    cursor: i64,
    has_x: bool,
    x: i64,
    has_y: bool,
    y: i64,
    output: *mut u8,
) -> i32 {
    let payload = display::view_payload(view, has_cursor.then_some(cursor), has_x.then_some(x), has_y.then_some(y));
    match payload {
        Some(bytes) if !output.is_null() => {
            unsafe { slice::from_raw_parts_mut(output, 10).copy_from_slice(&bytes) };
            1
        }
        _ => 0,
    }
}

pub use crate::display::{COMMAND_LEFT_CLICK, COMMAND_MOVE, COMMAND_OTHER, COMMAND_PASS};

/// -1 unsupported, 0 input, 1 preview, 2 select (`selected` gets the tile index).
///
/// # Safety
/// `layout` null (one display) or as in `arranged`; `preview` valid; `selected` null or valid.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_display_route(
    layout: *const Layout,
    tiles: *const Rect,
    preview: *mut Preview,
    command: i32,
    x: i64,
    y: i64,
    absolute: bool,
    holding: bool,
    selected: *mut i32,
) -> i32 {
    let Some(preview) = (unsafe { preview.as_mut() }) else { return -1 };
    let command = match command {
        COMMAND_MOVE => Command::Move { x, y, absolute },
        COMMAND_LEFT_CLICK => Command::LeftClick,
        COMMAND_PASS => Command::Pass,
        _ => Command::Other,
    };
    let route = display::route(unsafe { arranged(layout, tiles) }, preview, command, holding);
    if let Route::Select(tile) = route {
        unsafe { store(selected, Some(tile as i32), -1) };
    }
    route.code()
}

/// # Safety
/// `output` null or valid for one write.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_cursor_rect(
    pointer_x: f64,
    pointer_y: f64,
    bounds: Rect,
    frame: Size,
    arrow: Size,
    hotspot_x: f64,
    hotspot_y: f64,
    top_left: bool,
    output: *mut Rect,
) -> bool {
    let rect = display::cursor_rect((pointer_x, pointer_y), bounds, frame, arrow, (hotspot_x, hotspot_y), top_left);
    unsafe { store(output, rect, Rect::default()) }
}
