use crate::composer_motion::{self, CloseHint, Fold, FoldSample, FoldSpring, Highlight, OrbTurn, Shimmer};

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_fold_spring(to: f64) -> FoldSpring {
    composer_motion::fold_spring(to)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_fold(fold: Fold, elapsed: f64) -> FoldSample {
    composer_motion::fold(fold, elapsed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_fold_width(progress: f64, field_width: f64, diameter: f64) -> f64 {
    composer_motion::fold_width(progress, field_width, diameter)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_highlight_target(
    enabled: bool,
    hovered: bool,
    pressed: bool,
    reduce_motion: bool,
) -> Highlight {
    composer_motion::highlight_target(enabled, hovered, pressed, reduce_motion)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_highlight_opacity(highlight: Highlight, elapsed: f64) -> f64 {
    composer_motion::highlight_opacity(highlight, elapsed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_orb_turn(from: f64, turning: bool, elapsed: f64) -> OrbTurn {
    composer_motion::orb_turn(from, turning, elapsed)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_shimmer(time: f64) -> Shimmer {
    composer_motion::shimmer(time)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_composer_close_hint(elapsed: f64) -> CloseHint {
    composer_motion::close_hint(elapsed)
}
