use crate::speech_meter::SpeechMeter;

#[unsafe(no_mangle)]
pub extern "C" fn skydive_speech_meter_new() -> *mut SpeechMeter {
    Box::into_raw(Box::default())
}

#[unsafe(no_mangle)]
#[allow(clippy::missing_safety_doc)]
pub unsafe extern "C" fn skydive_speech_meter_free(meter: *mut SpeechMeter) {
    if !meter.is_null() {
        drop(unsafe { Box::from_raw(meter) });
    }
}

#[unsafe(no_mangle)]
#[allow(clippy::missing_safety_doc)]
pub unsafe extern "C" fn skydive_speech_meter_feed(
    meter: *mut SpeechMeter,
    samples: *const i16,
    count: usize,
    start: f64,
    now: f64,
) -> bool {
    if samples.is_null() {
        return false;
    }
    let samples = unsafe { std::slice::from_raw_parts(samples, count) };
    unsafe { meter.as_mut() }.is_some_and(|meter| meter.feed(samples, start, now))
}

#[unsafe(no_mangle)]
#[allow(clippy::missing_safety_doc)]
pub unsafe extern "C" fn skydive_speech_meter_level(meter: *const SpeechMeter, now: f64) -> f64 {
    unsafe { meter.as_ref() }.map_or(0.0, |meter| meter.level(now))
}
