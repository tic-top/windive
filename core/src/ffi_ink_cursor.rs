use std::slice;

use crate::annotations::cursor::{Note, Sprite};
use crate::annotations::direction;
use crate::annotations::platter::{Bridge, Canvas, Layout, Rgba, Row, Shadow, Text, shadow};
use crate::ffi_annotations::SkydiveAnnotations;
use crate::ffi_ink::guarded;
use crate::inspection::geometry::Rect;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveInkText {
    pub size: f64,
    pub ascent: f64,
    pub descent: f64,
    pub line: f64,
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
    pub platter: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkydiveInkNote {
    pub key: u64,
    pub text: SkydiveInkText,
    pub layout: Layout,
    pub whole: Rect,
    pub ink: Rgba,
    pub fill: Rgba,
}

impl From<&SkydiveInkText> for Text {
    fn from(text: &SkydiveInkText) -> Self {
        Text {
            size: text.size,
            ascent: text.ascent,
            descent: text.descent,
            line: text.line,
            anchor: (text.x, text.y),
            canvas: Canvas { width: text.width, height: text.height },
            platter: text.platter,
        }
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_rtl(units: *const u16, count: u32) -> bool {
    if units.is_null() {
        return false;
    }
    let units = unsafe { slice::from_raw_parts(units, count as usize) };
    direction::rtl(char::decode_utf16(units.iter().copied()).flatten())
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_ink_shadow(size: f64) -> Shadow {
    shadow(size)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_wrap(text: *const SkydiveInkText) -> f64 {
    unsafe { text.as_ref() }.map_or(0.0, |text| Text::from(text).wrap())
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_rows(text: *const SkydiveInkText, rows: *mut Row, count: u32) -> u32 {
    let Some(text) = (unsafe { text.as_ref() }) else { return 0 };
    if rows.is_null() {
        return 0;
    }
    Text::from(text).place(unsafe { slice::from_raw_parts_mut(rows, count as usize) }) as u32
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_layout(
    text: *const SkydiveInkText,
    rows: *const Row,
    count: u32,
    row: u32,
    written: f64,
    previous: f64,
    out: *mut Layout,
) -> bool {
    let (Some(text), Some(out)) = (unsafe { text.as_ref() }, unsafe { out.as_mut() }) else { return false };
    if rows.is_null() {
        return false;
    }
    let rows = unsafe { slice::from_raw_parts(rows, count as usize) };
    let text = Text::from(text);
    let layout = if row < count { text.writing(rows, row as usize, written, previous) } else { text.layout(rows) };
    let Some(layout) = layout else { return false };
    *out = layout;
    true
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_stillness(handle: *mut SkydiveAnnotations, reduced: bool) {
    guarded(handle, |handle| handle.board.reduce(reduced));
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_writing(handle: *mut SkydiveAnnotations, surface: u64, index: u32) -> u64 {
    guarded(handle, |handle| {
        let cursors = handle.board.cursors((surface != 0).then_some(surface))?;
        cursors.cursors.get(index as usize)?.key
    })
    .unwrap_or_default()
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_note(
    handle: *mut SkydiveAnnotations,
    surface: u64,
    note: *const SkydiveInkNote,
    now: f64,
) {
    let Some(note) = (unsafe { note.as_ref() }) else { return };
    guarded(handle, |handle| {
        if let Some(cursors) = handle.board.cursors((surface != 0).then_some(surface)) {
            let SkydiveInkNote { key, ref text, layout, whole, ink, fill } = *note;
            cursors.describe(Note { key, text: text.into(), layout, whole, ink, fill }, now);
        }
    });
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_cursor(
    handle: *mut SkydiveAnnotations,
    surface: u64,
    index: u32,
    now: f64,
    out: *mut Sprite,
) -> bool {
    let Some(out) = (unsafe { out.as_mut() }) else { return false };
    let sprite =
        guarded(handle, |handle| handle.board.cursors((surface != 0).then_some(surface))?.sprite(index as usize, now));
    *out = sprite.unwrap_or_default();
    sprite.is_some()
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_bridge(
    cursor: *const Sprite,
    x: f64,
    y: f64,
    pixel: f64,
    out: *mut u8,
    width: u32,
    height: u32,
    stride: u32,
) {
    let Some(cursor) = (unsafe { cursor.as_ref() }).filter(|cursor| cursor.bridged) else { return };
    if out.is_null() || stride < width {
        return;
    }
    let bridge =
        Bridge { body: cursor.body, size: cursor.size, multiline: cursor.multiline, dot: (cursor.x, cursor.y) };
    for row in 0..height {
        let line = unsafe { slice::from_raw_parts_mut(out.add(row as usize * stride as usize), width as usize) };
        for (column, value) in line.iter_mut().enumerate() {
            let point = (x + column as f64 * pixel, y + f64::from(row) * pixel);
            *value = (bridge.coverage(cursor.strength, point, pixel) * 255.0).round() as u8;
        }
    }
}
