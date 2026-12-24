//! Inspection sizes, capture timestamps and frame/screen coordinate mapping.
//!
//! See `core/tests/fixtures/inspection`. Every expression keeps the
//! Swift `CGFloat` (f64) operation order so results are bit-identical.

/// A width and height in pixels or points (`CGSize`).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Size {
    pub width: f64,
    pub height: f64,
}

impl Size {
    pub const ZERO: Size = Size { width: 0.0, height: 0.0 };

    pub const fn new(width: f64, height: f64) -> Size {
        Size { width, height }
    }
}

use crate::swift_math::{max, min};

/// Both sizes finite and within `2...Int32.max`.
pub fn valid_sizes(points: Size, native: Size) -> bool {
    [points.width, points.height, native.width, native.height]
        .iter()
        .all(|value| value.is_finite() && *value >= 2.0 && *value <= i32::MAX as f64)
}

/// Scales `size` and rounds each axis to an even value no larger than `native`.
pub fn rounded_size(size: Size, scale: f64, native: Size) -> Size {
    let even = |dimension: f64, limit: f64| min((dimension * scale / 2.0).round(), (limit / 2.0).floor()) * 2.0;
    Size::new(even(size.width, native.width), even(size.height, native.height))
}

/// 32×32 blocks. The original truncates the padded axis to an integer first,
/// then `(n + 31) / 32`.
pub fn blocks(size: Size, extra: Size) -> i64 {
    (((size.width + extra.width) as i64 + 31) / 32) * (((size.height + extra.height) as i64 + 31) / 32)
}

/// Original sizing rule: the largest uniform scale whose grid fits `budget`
/// blocks with at most 255 blocks per axis, even and never enlarging. Zero
/// size for invalid input, as in the original.
pub fn fit(native: Size, budget: i64, extra: Size) -> Size {
    if budget < 1 || native.width < 2.0 || native.height < 2.0 {
        return Size::ZERO;
    }
    let mut scale = 0.0;
    for count in 1..=budget.min(255) {
        let width = ((count * 32) as f64 - extra.width) / native.width;
        let height = ((255.min(budget / count) * 32) as f64 - extra.height) / native.height;
        scale = max(scale, min(width, height));
    }
    rounded_size(native, scale, native)
}

/// Original sizing rule (default `edge:1024`, even).
pub fn edge_size(native: Size) -> Size {
    let scale = min(1.0, 1024.0 / max(native.width, native.height));
    Size::new(
        max(2.0, (native.width * scale / 2.0).floor() * 2.0),
        max(2.0, (native.height * scale / 2.0).floor() * 2.0),
    )
}

/// Original sizing rule: with several displays, a long edge of
/// at least 512 shrinks by the strip width, no longer limited by the native size.
pub fn strip_size(base: Size, strip: f64) -> Size {
    let edge = max(base.width, base.height);
    if edge < 512.0 {
        return base;
    }
    let scale = (edge - strip + 32.0) / edge;
    Size::new(
        max(2.0, (base.width * scale / 2.0).round() * 2.0),
        max(2.0, (base.height * scale / 2.0).round() * 2.0),
    )
}

/// Original sizing rule: 768 blocks for ordinary frames, enlarged to 41% of
/// the display's logical points when smaller.
pub fn stream_size(base: Size, points: Size, native: Size, extra: Size) -> Size {
    if blocks(base, extra) > 768 {
        return fit(native, 768, extra);
    }
    if !(base.width < points.width * 0.41 || base.height < points.height * 0.41) {
        return base;
    }
    let minimum = rounded_size(points, 0.41, native);
    let larger = fit(native, 768.min(blocks(minimum, extra)), extra);
    if larger.width >= base.width && larger.height >= base.height { larger } else { base }
}

/// Size of ordinary video frames for a display of `points` logical points and
/// `native` pixels, with an optional thumbnail strip (multi-display).
pub fn video_size(points: Size, native: Size, strip: f64) -> Option<Size> {
    if !valid_sizes(points, native) || !strip.is_finite() || !(0.0..=256.0).contains(&strip) {
        return None;
    }
    let extra = if points.height > points.width { Size::new(0.0, strip) } else { Size::new(strip, 0.0) };
    let mut base = edge_size(native);
    if strip > 0.0 {
        base = strip_size(base, strip);
    }
    let size = stream_size(base, points, native, extra);
    (size.width >= 2.0 && size.height >= 2.0).then_some(size)
}

/// Original sizing rule: points and native size scaled by the
/// composite/active ratio, 78% of the points, at most 2048 blocks.
pub fn detail_size(points: Size, native: Size, multi_display: Option<(Size, Size)>) -> Option<Size> {
    if !valid_sizes(points, native) {
        return None;
    }
    let x = multi_display.map_or(1.0, |(active, composite)| composite.width / active.width);
    let y = multi_display.map_or(1.0, |(active, composite)| composite.height / active.height);
    let points = Size::new(points.width * x, points.height * y);
    let native = Size::new(native.width * x, native.height * y);
    if !valid_sizes(points, native) {
        return None;
    }
    let preferred = rounded_size(points, 0.78, native);
    let size = fit(native, 2048.min(blocks(preferred, Size::ZERO)), Size::ZERO);
    (size.width >= 2.0 && size.height >= 2.0).then_some(size)
}

/// The pixel of a `destination`-wide axis whose centre is closest to the
/// centre of pixel `value` on a `source`-wide axis.
pub fn pixel(value: f64, source: f64, destination: f64) -> f64 {
    ((value.floor() + 0.5) * destination / source).floor()
}

/// An NTP timestamp in nanoseconds as 32.32 fixed point and in milliseconds.
pub fn capture_time(ntp_ns: u64) -> (u64, i64) {
    let seconds = ntp_ns / 1_000_000_000;
    let fraction = ((ntp_ns % 1_000_000_000) << 32) / 1_000_000_000;
    ((seconds << 32) | fraction, (seconds * 1000 + ((fraction * 1000) >> 32)) as i64)
}

/// The capture time a 90 kHz RTP timestamp stands for, given the capture time
/// the encoder was handed (both NTP ms), or `None` when they disagree.
pub fn encoder_ntp(rtp: u32, capture_ntp: i64) -> Option<i64> {
    if capture_ntp <= 0 || capture_ntp > i64::MAX / 1_000_000 {
        return None;
    }
    let reference = (capture_ntp as u32).wrapping_mul(90);
    let ticks = rtp.wrapping_sub(reference) as i32 as i64;
    if ticks % 90 != 0 {
        return None;
    }
    let stamp = capture_ntp + ticks / 90;
    (stamp > 0).then_some(stamp)
}

/// A `CGRect`: a display in screen points (macOS) or pixels (Windows), or a
/// thumbnail tile in composed-frame pixels from the top left. `SkydiveRect` in C.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Rect {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

impl Rect {
    pub const fn new(x: f64, y: f64, width: f64, height: f64) -> Rect {
        Rect { x, y, width, height }
    }

    pub fn max_x(&self) -> f64 {
        self.x + self.width
    }

    pub fn max_y(&self) -> f64 {
        self.y + self.height
    }

    pub fn finite(&self) -> bool {
        [self.x, self.y, self.width, self.height].iter().all(|value| value.is_finite())
            && self.max_x().is_finite()
            && self.max_y().is_finite()
    }

    /// `CGRectContainsPoint`: the minimum edges are inside, the maximum edges
    /// are not, and an empty rectangle contains nothing (for a zero or
    /// negative size the edge test alone already fails).
    pub fn contains(&self, x: f64, y: f64) -> bool {
        self.width > 0.0 && self.height > 0.0 && x >= self.x && x < self.max_x() && y >= self.y && y < self.max_y()
    }
}

fn valid_frame(width: i64, height: i64, bounds: Rect) -> bool {
    width > 0 && height > 0 && bounds.width > 0.0 && bounds.height > 0.0 && bounds.finite()
}

fn edge(pixel: i64, size: i64, origin: f64, extent: f64) -> f64 {
    origin + pixel as f64 / size as f64 * extent
}

pub fn frame_to_screen(x: i64, y: i64, width: i64, height: i64, bounds: Rect) -> Option<(f64, f64)> {
    if !valid_frame(width, height, bounds) || !(0..width).contains(&x) || !(0..height).contains(&y) {
        return None;
    }
    let point = (edge(x, width, bounds.x, bounds.width), edge(y, height, bounds.y, bounds.height));
    bounds.contains(point.0, point.1).then_some(point)
}

/// Frame pixel under a screen position (`Desktop.pixel(at:in:clamped:)`).
/// Outside the display it is `None`, or the nearest edge pixel when `clamped`.
pub fn screen_to_frame(px: f64, py: f64, width: i64, height: i64, bounds: Rect, clamped: bool) -> Option<(i64, i64)> {
    if !valid_frame(width, height, bounds) || !px.is_finite() || !py.is_finite() || !(clamped || bounds.contains(px, py))
    {
        return None;
    }
    let index = |at: f64, size: i64, origin: f64, extent: f64| -> i64 {
        let fraction = (at - origin) / extent;
        if fraction <= 0.0 {
            return 0;
        }
        if fraction >= 1.0 {
            return size - 1;
        }
        let pixel = ((fraction * size as f64).floor() as i64).min(size - 1);
        if pixel > 0 && edge(pixel, size, origin, extent) > at {
            pixel - 1
        } else if pixel + 1 < size && edge(pixel + 1, size, origin, extent) <= at {
            pixel + 1
        } else {
            pixel
        }
    };
    Some((index(px, width, bounds.x, bounds.width), index(py, height, bounds.y, bounds.height)))
}

pub fn target_bitrate(pixels: i64, fps: f64, scale: f64) -> i64 {
    let base = max(500_000.0, pixels.saturating_mul(4) as f64);
    max(1.0, (base * max(60.0, fps) / 60.0 * scale).round()) as i64
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn retina_sizes_match_compare_size_output() {
        let points = Size::new(1512.0, 982.0);
        let native = Size::new(3024.0, 1964.0);
        assert_eq!(video_size(points, native, 0.0), Some(Size::new(1024.0, 664.0)));
        assert_eq!(detail_size(points, native, None), Some(Size::new(1182.0, 768.0)));
        assert_eq!(blocks(Size::new(1182.0, 768.0), Size::ZERO), 888);
        let points = Size::new(1440.0, 900.0);
        let native = Size::new(2880.0, 1800.0);
        assert_eq!(video_size(points, native, 0.0), Some(Size::new(1024.0, 640.0)));
        assert_eq!(detail_size(points, native, None), Some(Size::new(1126.0, 704.0)));
    }

    #[test]
    fn invalid_inputs() {
        assert_eq!(fit(Size::new(1.0, 100.0), 768, Size::ZERO), Size::ZERO);
        assert_eq!(fit(Size::new(100.0, 100.0), 0, Size::ZERO), Size::ZERO);
        assert_eq!(video_size(Size::new(100.0, 100.0), Size::new(100.0, 100.0), 257.0), None);
        assert_eq!(video_size(Size::new(f64::NAN, 100.0), Size::new(100.0, 100.0), 0.0), None);
        assert_eq!(detail_size(Size::new(1.0, 100.0), Size::new(100.0, 100.0), None), None);
    }

    #[test]
    fn capture_times() {
        let epoch = 2_208_988_800_000_000_000u64;
        assert_eq!(capture_time(epoch + 500_000_000), (0x83aa_7e80_8000_0000, 2_208_988_800_500));
        assert_eq!(capture_time(epoch + 1_000_000).1, 2_208_988_800_000);
        assert_eq!(capture_time(epoch + 1_000_001).1, 2_208_988_800_001);
        assert_eq!(capture_time(4_294_967_296_000_000_000), (0, 4_294_967_296_000));
        assert_eq!(encoder_ntp(1000u32.wrapping_mul(90), 1000), Some(1000));
        assert_eq!(encoder_ntp(1000u32.wrapping_mul(90) + 45, 1000), None);
        assert_eq!(encoder_ntp(0, 0), None);
    }

    #[test]
    fn mapping() {
        let bounds = Rect { x: 100.0, y: 50.0, width: 200.0, height: 100.0 };
        assert_eq!(frame_to_screen(0, 0, 100, 50, bounds), Some((100.0, 50.0)));
        assert_eq!(frame_to_screen(256, 288, 1024, 576, Rect::new(0.0, 0.0, 1920.0, 1080.0)), Some((480.0, 540.0)));
        assert_eq!(frame_to_screen(100, 0, 100, 50, bounds), None);
        assert_eq!(screen_to_frame(299.0, 149.0, 100, 50, bounds, false), Some((99, 49)));
        assert_eq!(screen_to_frame(400.0, 0.0, 100, 50, bounds, false), None);
        assert_eq!(screen_to_frame(400.0, 0.0, 100, 50, bounds, true), Some((99, 0)));
        assert_eq!(pixel(10.7, 100.0, 200.0), 21.0);
    }

    #[test]
    fn target_bitrate_matches_compare_rate_samples() {
        assert_eq!(target_bitrate(100, 30.0, 1.0), 500_000);
        assert_eq!(target_bitrate(640 * 480, 60.0, 1.0), 1_228_800);
        assert_eq!(target_bitrate(640 * 480, 120.0, 0.75), 1_843_200);
        assert_eq!(target_bitrate(1600 * 900, 60.0, 1.0), 5_760_000);
        assert_eq!(target_bitrate(16 * 16, 60.0, 1.0), 500_000);
        assert_eq!(target_bitrate(3840 * 2160, 60.0, 1.0), 33_177_600);
        assert_eq!(target_bitrate(640 * 480, 1.0, 0.0), 1);
        assert_eq!(target_bitrate(640 * 480, 59.94, 1.0), 1_228_800);
    }
}
