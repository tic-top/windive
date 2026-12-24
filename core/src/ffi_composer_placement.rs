use crate::composer_placement::{self, Anchor, ComposerDrag, ComposerScreen, Glide, Placement};

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_place(screen: ComposerScreen, content_width: f64, height: f64) -> Placement {
    composer_placement::place(screen, content_width, (height > 0.0).then_some(height))
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_snap(from: i32, placement: Placement, start: f64, drag: ComposerDrag) -> i32 {
    let from = Anchor::from_raw(from).unwrap_or(Anchor::Center);
    composer_placement::snap(from, placement, start, drag) as i32
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_drag(last: ComposerDrag, translation: f64, time: f64) -> ComposerDrag {
    composer_placement::drag(last, translation, time)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_glide(offset: f64, velocity: f64, elapsed: f64, scale: f64) -> Glide {
    composer_placement::glide(offset, velocity, elapsed, scale)
}
