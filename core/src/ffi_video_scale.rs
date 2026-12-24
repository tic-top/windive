use std::ffi::{CStr, c_char};

use crate::inspection::geometry::Size;
use crate::inspection::scale::scaled_video_size;

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_scaled_video_size(points: Size, native: Size, strip: f64, scale: *const c_char) -> Size {
    let id = if scale.is_null() { None } else { unsafe { CStr::from_ptr(scale) }.to_str().ok() };
    scaled_video_size(points, native, strip, id).unwrap_or(Size::ZERO)
}
