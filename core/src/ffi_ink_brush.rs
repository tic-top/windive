use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::Arc;

use crate::annotations::stroke::{Patch, Pixels, Stroke};
use crate::ffi_annotations::SkydiveAnnotations;
use crate::ffi_ink::guarded;
use crate::inspection::geometry::Rect;

pub type SkydiveInkStroke = Stroke;
pub type SkydiveInkPatch = Patch;

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct SkydiveInkPixels {
    pub pixels: *mut u8,
    pub stride: usize,
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_stroke(
    handle: *mut SkydiveAnnotations,
    surface: u64,
    key: u64,
) -> *const SkydiveInkStroke {
    guarded(handle, |handle| handle.board.stroke((surface != 0).then_some(surface), key))
        .map_or(std::ptr::null(), Arc::into_raw)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_stroke_free(stroke: *const SkydiveInkStroke) {
    if !stroke.is_null() {
        drop(unsafe { Arc::from_raw(stroke) });
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_patch(
    stroke: *const SkydiveInkStroke,
    area: Rect,
    scale: f64,
    out: *mut SkydiveInkPatch,
) -> bool {
    let Some(stroke) = (unsafe { stroke.as_ref() }).filter(|_| !out.is_null() && area.finite() && scale > 0.0) else {
        return false;
    };
    let Some(patch) = stroke.patch(area, scale) else { return false };
    unsafe { out.write(patch) };
    true
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_brush(
    stroke: *const SkydiveInkStroke,
    whole: bool,
    patch: *mut SkydiveInkPatch,
    cells: *mut u8,
    bytes: usize,
) -> bool {
    let (Some(stroke), Some(patch)) = (unsafe { stroke.as_ref() }, unsafe { patch.as_mut() }) else { return false };
    if cells.is_null() {
        return false;
    }
    let cells = unsafe { std::slice::from_raw_parts_mut(cells, bytes) };
    catch_unwind(AssertUnwindSafe(|| stroke.paint(patch, cells, whole))).unwrap_or(false)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_lay(
    patch: *const SkydiveInkPatch,
    cells: *const u8,
    bytes: usize,
    into: SkydiveInkPixels,
    erase: bool,
) {
    let Some(patch) = (unsafe { patch.as_ref() }) else { return };
    let side = i32::MAX as u32 / 4;
    if cells.is_null()
        || into.pixels.is_null()
        || into.width == 0
        || into.height == 0
        || into.width > side
        || into.height > side
        || into.stride < into.width as usize * 4
    {
        return;
    }
    let cells = unsafe { std::slice::from_raw_parts(cells, bytes) };
    let size = into.stride * (into.height as usize - 1) + into.width as usize * 4;
    let bytes = unsafe { std::slice::from_raw_parts_mut(into.pixels, size) };
    let mut into = Pixels { x: into.x, y: into.y, width: into.width, height: into.height, stride: into.stride, bytes };
    let _ = catch_unwind(AssertUnwindSafe(|| patch.lay(cells, &mut into, erase)));
}
