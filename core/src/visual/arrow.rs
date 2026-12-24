use std::f64::consts::TAU;

use super::onboarding::TIMINGS;

pub fn aim(right: f64, up: f64) -> Option<f64> {
    (right.is_finite() && up.is_finite() && (right != 0.0 || up != 0.0)).then(|| (-right).atan2(up))
}

pub fn turned(elapsed: f64) -> f64 {
    sprung(TIMINGS.arrow_duration, 1.0 - TIMINGS.arrow_bounce, elapsed)
}

pub fn sprung(response: f64, damping: f64, elapsed: f64) -> f64 {
    if response.is_nan() || response <= 0.0 || elapsed.is_nan() || elapsed == f64::INFINITY {
        return 1.0;
    }
    let time = elapsed.max(0.0);
    let speed = TAU / response;
    let swing = speed * (1.0 - damping * damping).sqrt();
    let (sine, cosine) = (swing * time).sin_cos();
    1.0 - (-damping * speed * time).exp() * (cosine + damping * speed / swing * sine)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_turn_that_never_started_is_over() {
        assert_eq!((turned(f64::INFINITY), turned(f64::NAN), turned(-1.0)), (1.0, 1.0, 0.0));
        assert_eq!((aim(f64::NAN, 1.0), aim(1.0, f64::INFINITY)), (None, None));
    }
}
