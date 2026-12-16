//! A scroll on Windows, in wheel delta. The core's `scroll` action is in
//! points, which macOS posts as pixel scroll events (`scrollWheelEvent2`,
//! units `.pixel`): `dy = -120` scrolls 120 points down. Windows has no pixel
//! wheel event; `MOUSEEVENTF_WHEEL` carries a delta where 120
//! (`WHEEL_DELTA`) is one notch, and the target app scrolls the user's
//! `SPI_GETWHEELSCROLLLINES` lines per notch (`SPI_GETWHEELSCROLLCHARS`
//! columns for `MOUSEEVENTF_HWHEEL`).
//!
//! A line is not a fixed height on Windows. The core uses Chromium's
//! (100 / 3 DIPs, so 100 DIPs per notch at the default 3 lines; Edge and
//! Chrome are where the model scrolls most), and DIPs are points. The original
//! Mac client has no Windows conversion to compare with.
//! Deltas need not be multiples of 120 (high-resolution wheels send less);
//! the fraction a whole delta cannot carry is passed back and added to the
//! next scroll on the same axis, so a run of small scrolls adds up.

/// One wheel notch (`WHEEL_DELTA`).
pub const WHEEL_DELTA: f64 = 120.0;
/// Lines per notch by default, and when the setting is 0 (wheel scrolling
/// off), a page (`WHEEL_PAGESCROLL`) or absurd.
pub const DEFAULT_LINES: u32 = 3;
/// Points one notch scrolls at [`DEFAULT_LINES`] (Chromium on Windows: a line is 100 / 3 DIPs).
pub const POINTS_PER_NOTCH: f64 = 100.0;

/// The whole wheel delta for scrolling `points` (positive up or right) with
/// `lines` per notch, plus the fraction left over, given the fraction `carry`
/// left by the previous scroll on this axis.
pub fn delta(points: f64, lines: u32, carry: f64) -> (i64, f64) {
    let lines = if (1..=100).contains(&lines) { lines } else { DEFAULT_LINES };
    let carry = if carry.is_finite() && carry.abs() < 1.0 { carry } else { 0.0 };
    let exact = points * WHEEL_DELTA * f64::from(DEFAULT_LINES) / (f64::from(lines) * POINTS_PER_NOTCH) + carry;
    let whole = exact.round();
    (whole as i64, exact - whole)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn notches_and_carry() {
        assert_eq!(delta(100.0, 3, 0.0), (120, 0.0));
        assert_eq!(delta(-120.0, 3, 0.0).0, -144);
        assert_eq!(delta(100.0, 6, 0.0).0, 60);
        assert_eq!(delta(100.0, 0, 0.0).0, 120);
        assert_eq!(delta(100.0, u32::MAX, 0.0).0, 120);
        // 1 point is 1.2: the 0.2s add up to a whole delta over five scrolls.
        let mut carry = 0.0;
        let mut sum = 0;
        for _ in 0..5 {
            let (whole, rest) = delta(1.0, 3, carry);
            sum += whole;
            carry = rest;
        }
        assert_eq!(sum, 6);
        assert!(carry.abs() < 1e-9);
        assert_eq!(delta(0.0, 3, f64::NAN), (0, 0.0));
    }
}
