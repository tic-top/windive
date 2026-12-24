use crate::microphone_audio;

#[unsafe(no_mangle)]
pub extern "C" fn skydive_microphone_admits(waiting: u32, frames: u32) -> bool {
    microphone_audio::admits(waiting, frames)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_microphone_volume(requested: f64) -> f64 {
    microphone_audio::volume(requested)
}

#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_microphone_amplify(samples: *mut i16, count: usize, volume: f64) {
    if !samples.is_null() {
        microphone_audio::amplify(unsafe { std::slice::from_raw_parts_mut(samples, count) }, volume);
    }
}

#[cfg(test)]
#[path = "../tests/microphone_audio/replay.rs"]
mod replay;
