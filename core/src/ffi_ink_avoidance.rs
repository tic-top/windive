use crate::annotations::avoidance::{PlatterOffset, PlatterSpring};

#[unsafe(no_mangle)]
pub extern "C" fn skydive_ink_platter_spring(spring: PlatterSpring, now: f64) -> PlatterOffset {
    let values = [spring.start, spring.initial_x, spring.initial_y, spring.velocity_x, spring.velocity_y, now];
    if !values.iter().all(|value| value.is_finite()) {
        return PlatterOffset { x: 0.0, y: 0.0, settled: true };
    }
    spring.offset(now)
}
