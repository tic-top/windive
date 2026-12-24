use crate::commands::stroke::{self, Kind, Step};

#[unsafe(no_mangle)]
#[allow(clippy::missing_safety_doc)]
pub unsafe extern "C" fn skydive_stroke_step(kind: u32, keys: u32, index: u32, text_ms: f64, out: *mut Step) -> bool {
    let Some(out) = (unsafe { out.as_mut() }) else { return false };
    let step = Kind::from_raw(kind).and_then(|kind| stroke::step(kind, keys, index, text_ms));
    *out = step.unwrap_or_default();
    step.is_some()
}
