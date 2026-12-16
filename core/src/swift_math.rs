//! Swift's `min` and `max` on `Double`, shared by every port of Swift code so
//! ties and NaN behave as in the original: a NaN second argument yields the
//! first, and neither is `f64::min`/`f64::max` (which skip NaN).

/// `Swift.min`: `y < x ? y : x`, the first argument wins ties.
#[inline]
pub fn min(x: f64, y: f64) -> f64 {
    if y < x { y } else { x }
}

/// `Swift.max`: `y >= x ? y : x`, the second argument wins ties.
#[inline]
pub fn max(x: f64, y: f64) -> f64 {
    if y >= x { y } else { x }
}
