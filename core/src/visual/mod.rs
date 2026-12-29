pub mod arrow;
pub mod blossom;
pub mod canopy;
pub mod dock;
pub mod flight;
pub mod keyboard;
pub mod keyframes;
pub mod onboarding;
pub mod receipt;
pub mod sky;
pub mod stopping;

fn mix(from: f64, to: f64, fraction: f64) -> f64 {
    from + (to - from) * fraction
}

fn remainder(value: f64, divisor: f64) -> f64 {
    let period = divisor.abs();
    let mut rest = (value % (period + period)).abs();
    if rest + rest > period {
        rest -= period;
        if rest + rest >= period {
            rest -= period;
        }
    }
    if value.is_sign_negative() { -rest } else { rest }
}

#[cfg(target_vendor = "apple")]
pub(crate) fn sine_and_cosine(angle: f64) -> (f64, f64) {
    #[repr(C)]
    struct Pair {
        sine: f64,
        cosine: f64,
    }
    unsafe extern "C" {
        fn __sincos_stret(angle: f64) -> Pair;
    }
    let pair = unsafe { __sincos_stret(angle) };
    (pair.sine, pair.cosine)
}

#[cfg(not(target_vendor = "apple"))]
pub(crate) fn sine_and_cosine(angle: f64) -> (f64, f64) {
    angle.sin_cos()
}

#[cfg(test)]
mod tests {
    use super::remainder;

    #[test]
    fn remainder_rounds_the_quotient_to_the_nearest_even_integer() {
        for (value, divisor, expected) in
            [(5.0, 3.0, -1.0), (4.0, 3.0, 1.0), (3.0, 2.0, -1.0), (5.0, 2.0, 1.0), (-5.0, 3.0, 1.0), (-7.5, 3.0, -1.5)]
        {
            assert_eq!(remainder(value, divisor), expected, "{value} {divisor}");
        }
        assert_eq!(remainder(1.0, 2.0), 1.0);
        assert!(remainder(f64::NAN, 2.0).is_nan());
    }
}
