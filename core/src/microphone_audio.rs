pub const BACKLOG_FRAMES: u32 = 48_000 * 30;

pub fn admits(waiting: u32, frames: u32) -> bool {
    waiting.checked_add(frames).is_some_and(|total| total <= BACKLOG_FRAMES)
}

pub fn volume(requested: f64) -> f64 {
    if requested.is_finite() { requested.clamp(0.0, 2.0) } else { 1.0 }
}

pub fn amplify(samples: &mut [i16], requested: f64) {
    let gain = volume(requested) as f32;
    if gain == 1.0 {
        return;
    }
    for sample in samples {
        *sample = (f32::from(*sample) * gain).round() as i16;
    }
}
