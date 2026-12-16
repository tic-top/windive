//! C ABI for the layout of one encoded frame (`frame::prefix_offset`), next to
//! `skydive_frame_prefix` in `ffi.rs`. Called once per frame: pointers in, a
//! plain integer out, no allocation. Declared in `include/SkydiveCore.h`.

use std::os::raw::c_int;
use std::slice;

use crate::frame;

/// Byte offset in one Annex B access unit where the `skydive_frame_prefix`
/// SEIs go: 0 unless the unit starts with an access unit delimiter (NAL type
/// 9), else the start code of the NAL unit after it. -1 when that delimiter
/// has no NAL unit after it, for a negative `size`, or for a NULL `unit` with
/// `size > 0`. An empty unit gives 0.
///
/// # Safety
/// `unit` must be null or valid for `size` reads.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_frame_prefix_offset(unit: *const u8, size: c_int) -> c_int {
    let unit = match (unit.is_null(), size) {
        (_, 0) => &[][..],
        (false, 1..) => unsafe { slice::from_raw_parts(unit, size as usize) },
        _ => return -1,
    };
    frame::prefix_offset(unit).map_or(-1, |offset| offset as c_int)
}
