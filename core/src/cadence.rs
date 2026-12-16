//! Frame pacing for the model video stream.
//!
//! Capture callbacks may run slightly early (`allow_early`), timer retries wait
//! strictly. `delay` returns 0 to let a frame through, otherwise the seconds to
//! wait. The arithmetic mirrors the original C core expression for expression,
//! so results are bit-identical (checked by `tests/reference.rs`).

/// Same layout as `SkydiveVideoCadence` in `include/SkydiveCore.h`.
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct VideoCadence {
    pub interval: f64,
    pub early_allowance: f64,
    pub next_time: f64,
    pub has_next_time: bool,
}

// `Swift.max`, deliberately not `f64::max`, whose NaN handling differs from the
// C original's `first < second ? second : first`. The two differ only for a
// tie between 0.0 and -0.0, and every use adds a positive interval or divides
// a positive constant by at least 1, so the results are the same.
use crate::swift_math::max;

impl VideoCadence {
    pub fn new(fps: f64, display_fps: f64) -> Self {
        Self {
            interval: 1.0 / max(1.0, fps),
            early_allowance: 0.5 / max(1.0, display_fps),
            next_time: 0.0,
            has_next_time: false,
        }
    }

    pub fn delay(&mut self, time: f64, allow_early: bool) -> f64 {
        if self.has_next_time {
            let due = self.next_time - if allow_early { self.early_allowance } else { 0.0 };
            if time < due {
                return self.next_time - time;
            }
        }
        let previous = if self.has_next_time { self.next_time } else { time };
        self.next_time = max(previous, time - self.early_allowance) + self.interval;
        self.has_next_time = true;
        0.0
    }

    pub fn reset(&mut self) {
        self.next_time = 0.0;
        self.has_next_time = false;
    }

    pub fn next_time(&self) -> Option<f64> {
        self.has_next_time.then_some(self.next_time)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn first_frame_passes_and_schedules_next() {
        let mut cadence = VideoCadence::new(2.0, 60.0);
        assert_eq!(cadence.delay(100.0, true), 0.0);
        assert_eq!(cadence.next_time(), Some(100.5));
        assert_eq!(cadence.delay(100.2, false), 100.5 - 100.2);
    }

    #[test]
    fn early_allowance_only_for_capture_callbacks() {
        let mut cadence = VideoCadence::new(1.0, 10.0); // allowance 0.05 s
        cadence.delay(10.0, false);
        let early = 11.0 - 0.04;
        assert!(cadence.clone().delay(early, false) > 0.0);
        assert_eq!(cadence.delay(early, true), 0.0);
    }

    #[test]
    fn reset_forgets_schedule_and_rates_clamp_to_one() {
        let mut cadence = VideoCadence::new(0.0, -5.0);
        assert_eq!(cadence.interval, 1.0);
        assert_eq!(cadence.early_allowance, 0.5);
        cadence.delay(3.0, false);
        cadence.reset();
        assert_eq!(cadence.next_time(), None);
        assert_eq!(cadence.delay(3.1, false), 0.0);
    }
}
