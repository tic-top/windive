use crate::ffi_visual::Point;
use crate::glass::halo::{self, Halo};
use crate::glass::header::{self, Header, Quadrant};
use crate::glass::material::{Input, Life, Look, TIMING, Timing};
use crate::glass::platter::{self, Frame, Landing, Size, WidthSpring};
use crate::glass::shadow::{self, Shadow};
use crate::visual::blossom::{self, Wall};

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_halo(elapsed: f64) -> Halo {
    halo::halo(elapsed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_halo_duration() -> f64 {
    halo::DURATION
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_header(
    progress: f64,
    bar_width: f64,
    rest_height: f64,
    diameter: f64,
    reduce_motion: bool,
) -> Header {
    header::header(progress, bar_width, rest_height, diameter, reduce_motion)
}

#[allow(clippy::missing_safety_doc, clippy::too_many_arguments)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_glass_contour(
    wall: *const Wall,
    width: f64,
    height: f64,
    radius: f64,
    petals: f64,
    rotation: f64,
    points: *mut Point,
    capacity: u32,
) -> u32 {
    let count = blossom::contour_points(width, height);
    if count <= capacity as usize {
        let wall = unsafe { &*wall };
        let quadrant = Quadrant::new(width / 2.0, height / 2.0, radius);
        for index in 0..count {
            let (x, y) = header::contour_point(wall, &quadrant, (width, height), petals, rotation, index);
            unsafe { points.add(index).write(Point { x, y }) };
        }
    }
    count as u32
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_resting(size: Size) -> Frame {
    platter::resting(size)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_departing(frame: Frame) -> Frame {
    platter::departing(frame)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_replacement(from: Frame, to: Size, progress: f64) -> Frame {
    platter::frame(from, to, progress)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_replacement_timing(from: Frame, to: Size) -> platter::Timing {
    platter::timing(from, to)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_replacement_progress(timing: platter::Timing, elapsed: f64) -> f64 {
    platter::progress(timing, elapsed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_materialized(progress: f64, height: f64) -> f64 {
    platter::materialized(progress, height)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_landed(elapsed: f64) -> f64 {
    platter::landed(elapsed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_landing(progress: f64, width: f64) -> Landing {
    platter::landing(progress, width)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_width_spring() -> WidthSpring {
    platter::WIDTH_SPRING
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_widened(elapsed: f64) -> f64 {
    platter::widened(elapsed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_shadow(petals: f64) -> Shadow {
    shadow::shadow(petals)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_shadow_reach(shadow: Shadow) -> f64 {
    shadow::reach(shadow)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_shadow_strength(shadow: Shadow, width: f64, height: f64, x: f64, y: f64) -> f64 {
    shadow::strength(shadow, width, height, x, y)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_glass_blossom_timing() -> Timing {
    TIMING
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_glass_blossom_reset(life: *mut Life) {
    unsafe { life.write(Life::default()) };
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_glass_blossom_tick(life: *mut Life, input: Input, timing: Timing, look: *mut Look) {
    unsafe { look.write((*life).tick(input, timing)) };
}
