use crate::ffi_visual::Point;
use crate::submit::droplet::{self, Droplet};
use crate::submit::ink::{self, Layout, Text};
use crate::submit::outline;
use crate::submit::{self, Animation, Motion};

#[unsafe(no_mangle)]
pub extern "C" fn skydive_submit_duration(animation: u8) -> f64 {
    Animation::from_code(animation).duration()
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_submit_motion(animation: u8, elapsed: f64) -> Motion {
    submit::motion(Animation::from_code(animation), elapsed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_submit_droplet(elapsed: f64) -> Droplet {
    droplet::droplet(elapsed)
}

unsafe fn trace(
    outline: impl FnOnce(&mut [(f64, f64)]) -> usize,
    points: *mut Point,
    capacity: usize,
) -> usize {
    let mut traced = [(0.0, 0.0); outline::POINTS];
    let count = outline(&mut traced).min(capacity);
    for (index, (x, y)) in traced[..count].iter().copied().enumerate() {
        unsafe { points.add(index).write(Point { x, y }) };
    }
    count
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_submit_header_edge(
    droplet: *const Droplet,
    inset: f64,
    points: *mut Point,
    capacity: usize,
) -> usize {
    let droplet = unsafe { &*droplet };
    unsafe { trace(|traced| outline::header_edge(droplet, inset, traced), points, capacity) }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_submit_contour(
    droplet: *const Droplet,
    inset: f64,
    points: *mut Point,
    capacity: usize,
) -> usize {
    let droplet = unsafe { &*droplet };
    unsafe { trace(|traced| outline::contour(droplet, inset, traced), points, capacity) }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_submit_ink_duration(animation: u8) -> f64 {
    Animation::from_code(animation).ink_duration()
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_submit_ink_layout(
    header_width: f64,
    header_height: f64,
    left: f64,
    text_right: f64,
    text_height: f64,
    line_height: f64,
    scale: f64,
) -> Layout {
    let text = Text { left, right: text_right, height: text_height, line_height };
    ink::layout(header_width, header_height, text, scale)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_submit_ink(layout: *const Layout, time: f64, source: *const u8, target: *mut u8) -> bool {
    let layout = unsafe { &*layout };
    let bytes = layout.bytes();
    let (source, target) =
        unsafe { (std::slice::from_raw_parts(source, bytes), std::slice::from_raw_parts_mut(target, bytes)) };
    ink::flow(layout, time, source, target)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_submit_ink_blur(
    width: u32,
    height: u32,
    deviation: f64,
    pixels: *mut u8,
    spare: *mut u8,
) -> bool {
    let (width, height) = (width as usize, height as usize);
    let bytes = width * height * 4;
    let (pixels, spare) =
        unsafe { (std::slice::from_raw_parts_mut(pixels, bytes), std::slice::from_raw_parts_mut(spare, bytes)) };
    ink::blur(width, height, deviation, pixels, spare)
}
