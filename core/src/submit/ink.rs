use std::f32::consts::PI;

use crate::motion::ease_smoothstep;

pub const DURATION: f64 = 218.0;

const FIRST_BLUR: f64 = 0.8;
const SECOND_BLUR: f64 = 1.6;
const FADE_POWER: f64 = 0.85;
const TEXT_MARGIN: f64 = 16.0;
const BELOW: f64 = 24.0;

const TAPS: usize = 16;
const TAP_SCALE: f32 = 1.0 / TAPS as f32;
const FIRST_WEIGHT: f32 = 1.68;
const WEIGHT_STEP: f32 = 1.36 / 15.0;
const HOLD: f32 = 53.0;
const FUNNEL: f32 = -0.001_314_924_4;
const SPREAD_START: f32 = 16.0;
const SPREAD_SPAN: f32 = 118.0;
const SPREAD: f32 = 27.0;
const TAIL_START: f32 = 140.0;
const TAIL_SPAN: f32 = 60.0;
const TAIL: f32 = 8.0;
const GATHER_END: f32 = 198.0;
const GATHER_POWER: f32 = 1.42;
const FALL_START: f32 = 52.0;
const FALL_SPAN: f32 = 122.0;
const FALL_SHORT: f32 = 3.5;
const LEAVE_START: f32 = 156.0;
const LEAVE_SPAN: f32 = 89.0;
const LEAVE: f32 = 19.5;
const FLATTEN: f32 = -0.52;
const STRETCH_START: f32 = 110.0;
const STRETCH_SPAN: f32 = 70.0;
const STRETCH: f32 = 0.4;
const LEAN_SPAN: f32 = 18.0;
const LEAN: f32 = 0.87;
const NARROWEST: f32 = 0.018;
const BEND: f32 = 0.9;
const BEND_REACH: f32 = 3.6;

const CHANNELS: usize = 4;
const BLUR_REACH: f64 = 3.0;
const MOST_BLUR: usize = 32;

pub struct Look {
    pub blur: f64,
    pub opacity: f64,
}

fn ramp(value: f64, start: f64, span: f64) -> f64 {
    ease_smoothstep(((value - start) / span).clamp(0.0, 1.0))
}

pub fn look(time: f64) -> Look {
    Look {
        blur: FIRST_BLUR * ramp(time, 20.0, 90.0) + SECOND_BLUR * ramp(time, 82.0, 87.0),
        opacity: (1.0 - ramp(time, 0.0, DURATION)).max(0.0).powf(FADE_POWER),
    }
}

#[derive(Clone, Copy, Debug)]
pub struct Text {
    pub left: f64,
    pub right: f64,
    pub height: f64,
    pub line_height: f64,
}

pub fn layout(header_width: f64, header_height: f64, text: Text, scale: f64) -> Layout {
    let height = (text.height + TEXT_MARGIN).max(header_height) + BELOW;
    let pixels = |size: f64| (size * scale).round() as u32;
    Layout {
        scale,
        text_right: text.right,
        text_height: text.height,
        header_height,
        width_scale: 1.0,
        left: text.left,
        top: (header_height - text.line_height) / 2.0,
        line_height: text.line_height,
        pixel_width: pixels(header_width),
        pixel_height: pixels(height),
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Layout {
    pub scale: f64,
    pub text_right: f64,
    pub text_height: f64,
    pub header_height: f64,
    pub width_scale: f64,
    pub left: f64,
    pub top: f64,
    pub line_height: f64,
    pub pixel_width: u32,
    pub pixel_height: u32,
}

impl Layout {
    pub fn bytes(&self) -> usize {
        self.pixel_width as usize * self.pixel_height as usize * CHANNELS
    }

    fn usable(&self) -> bool {
        let sizes = [self.scale, self.text_height, self.header_height, self.width_scale, self.line_height];
        sizes.into_iter().all(|size| size.is_finite() && size > 0.0)
            && [self.text_right, self.left, self.top].into_iter().all(f64::is_finite)
            && self.pixel_width > 0
            && self.pixel_height > 0
    }
}

fn step(value: f32, start: f32, span: f32) -> f32 {
    let x = ((value - start) / span).clamp(0.0, 1.0);
    x * x * (3.0 - 2.0 * x)
}

#[derive(Clone, Copy, Default)]
struct Tap {
    fall: f32,
    flat: f32,
    stretch: f32,
    lean: f32,
    width: f32,
    bend: f32,
    reach: f32,
    weight: f32,
}

struct Side {
    taps: [Tap; TAPS],
}

struct Flow {
    center: f32,
    middle: f32,
    line: f32,
    text_height: f32,
    top: f32,
    left: Side,
    right: Side,
}

impl Flow {
    fn new(layout: &Layout, time: f32) -> Flow {
        let center = (f64::from(layout.pixel_width) / layout.scale / 2.0) as f32;
        let (top, line_height) = (layout.top as f32, layout.line_height as f32);
        let (text_height, header) = (layout.text_height as f32, layout.header_height as f32);
        let left_extent = center - layout.left as f32;
        let right_extent = (layout.text_right as f32 - center).max(0.0);
        let line = text_height.min(line_height.max(header - 2.0 * top));
        let middle = line * 0.5 + top;
        let drop = header - FALL_SHORT - middle;
        let spread = SPREAD * step(time, SPREAD_START, SPREAD_SPAN) + TAIL * step(time, TAIL_START, TAIL_SPAN);
        let side = |hold: f32, extent: f32| Side {
            taps: std::array::from_fn(|index| {
                let index = index as f32;
                let time = time - spread / (TAPS - 1) as f32 * index;
                let gathered = ((time - hold) / (GATHER_END - hold)).clamp(0.0, 1.0).powf(GATHER_POWER).clamp(0.0, 1.0);
                let gathered = gathered * gathered * (3.0 - 2.0 * gathered);
                Tap {
                    fall: drop * step(time, FALL_START, FALL_SPAN) + LEAVE * step(time, LEAVE_START, LEAVE_SPAN),
                    flat: 1.0 + gathered * FLATTEN,
                    stretch: STRETCH * step(time, STRETCH_START, STRETCH_SPAN),
                    lean: line_height * LEAN * (gathered * PI).sin() / line,
                    width: ((1.0 - gathered) * (1.0 - NARROWEST) + NARROWEST) * layout.width_scale as f32,
                    bend: 1.0 - gathered * BEND,
                    reach: gathered * BEND_REACH / extent.max(1.0),
                    weight: (FIRST_WEIGHT - index * WEIGHT_STEP) * TAP_SCALE,
                }
            }),
        };
        let hold = HOLD * (1.0 - right_extent / left_extent).clamp(0.0, 1.0);
        Flow {
            center,
            middle,
            line,
            text_height,
            top,
            left: side(0.0, left_extent),
            right: side(hold, right_extent),
        }
    }
}

struct Image<'a> {
    bytes: &'a [u8],
    width: usize,
    height: usize,
    first: usize,
    last: usize,
}

impl Image<'_> {
    fn new(bytes: &[u8], width: usize, height: usize) -> Image<'_> {
        let filled = |row: &&[u8]| row.iter().any(|value| *value != 0);
        let first = bytes.chunks_exact(width * CHANNELS).take_while(|row| !filled(row)).count();
        let last = height - bytes.chunks_exact(width * CHANNELS).rev().take_while(|row| !filled(row)).count();
        Image { bytes, width, height, first, last }
    }

    fn add(&self, sum: &mut [f32; CHANNELS], x: f32, y: f32, weight: f32) {
        let (x, y) = ((x - 0.5).clamp(0.0, (self.width - 1) as f32), (y - 0.5).clamp(0.0, (self.height - 1) as f32));
        let (column, row) = (x as usize, y as usize);
        if row >= self.last || row + 1 < self.first {
            return;
        }
        let (right, below) = ((column + 1).min(self.width - 1), (row + 1).min(self.height - 1));
        let (across, down) = (x - column as f32, y - row as f32);
        for (column, row, share) in [
            (column, row, (1.0 - across) * (1.0 - down)),
            (right, row, across * (1.0 - down)),
            (column, below, (1.0 - across) * down),
            (right, below, across * down),
        ] {
            let start = (row * self.width + column) * CHANNELS;
            for (value, byte) in sum.iter_mut().zip(&self.bytes[start..start + CHANNELS]) {
                *value += f32::from(*byte) * share * weight;
            }
        }
    }
}

pub fn flow(layout: &Layout, time: f64, source: &[u8], target: &mut [u8]) -> bool {
    if !layout.usable() || !time.is_finite() || source.len() != layout.bytes() || target.len() != layout.bytes() {
        return false;
    }
    let (width, height) = (layout.pixel_width as usize, layout.pixel_height as usize);
    let (image, flow, scale) = (Image::new(source, width, height), Flow::new(layout, time as f32), layout.scale as f32);
    for column in 0..width {
        let across = (column as f32 + 0.5) / scale - flow.center;
        let taps = if across > 0.0 { &flow.right.taps } else { &flow.left.taps };
        let funnel = (across * across * FUNNEL).exp();
        let lean = (across / LEAN_SPAN).clamp(-1.0, 1.0);
        let side = if across == 0.0 { 0.0 } else { across.signum() };
        for row in 0..height {
            let y = (row as f32 + 0.5) / scale;
            let mut sum = [0.0; CHANNELS];
            for tap in taps {
                let down = (y - (flow.middle + tap.fall * funnel)) / (tap.flat + tap.stretch * funnel);
                let source_y = (down / flow.line + 0.5) * flow.text_height + flow.top;
                let distance = (across + tap.lean * lean * down).abs() / tap.width;
                let bend = (tap.bend * tap.bend + tap.reach * distance).sqrt() + tap.bend;
                let source_x = flow.center + 2.0 * side * distance / bend;
                image.add(&mut sum, source_x * scale, source_y * scale, tap.weight);
            }
            let start = (row * width + column) * CHANNELS;
            for (byte, value) in target[start..start + CHANNELS].iter_mut().zip(sum) {
                *byte = value.round().clamp(0.0, 255.0) as u8;
            }
        }
    }
    true
}

fn blur_line(weights: &[f32], count: usize, from: &[u8], to: &mut [u8], start: usize, stride: usize) {
    for index in 0..count {
        let mut sum = [0.0; CHANNELS];
        for (offset, weight) in weights.iter().enumerate() {
            let ends = [index.checked_sub(offset), (offset > 0).then_some(index + offset).filter(|at| *at < count)];
            for at in ends.into_iter().flatten() {
                let at = start + at * stride;
                for (value, byte) in sum.iter_mut().zip(&from[at..at + CHANNELS]) {
                    *value += f32::from(*byte) * weight;
                }
            }
        }
        let at = start + index * stride;
        for (byte, value) in to[at..at + CHANNELS].iter_mut().zip(sum) {
            *byte = value.round().clamp(0.0, 255.0) as u8;
        }
    }
}

pub fn blur(width: usize, height: usize, deviation: f64, pixels: &mut [u8], spare: &mut [u8]) -> bool {
    let bytes = width * height * CHANNELS;
    if pixels.len() != bytes || spare.len() != bytes || !deviation.is_finite() {
        return false;
    }
    let reach = ((deviation * BLUR_REACH).ceil().max(0.0) as usize).min(MOST_BLUR - 1);
    if reach == 0 {
        return true;
    }
    let mut weights = [0.0; MOST_BLUR];
    for (offset, weight) in weights.iter_mut().enumerate().take(reach + 1) {
        *weight = (-((offset * offset) as f64) / (2.0 * deviation * deviation)).exp() as f32;
    }
    let total = weights[0] + 2.0 * weights[1..=reach].iter().sum::<f32>();
    weights.iter_mut().for_each(|weight| *weight /= total);
    let weights = &weights[..=reach];
    for row in 0..height {
        blur_line(weights, width, pixels, spare, row * width * CHANNELS, CHANNELS);
    }
    for column in 0..width {
        blur_line(weights, height, spare, pixels, column * CHANNELS, width * CHANNELS);
    }
    true
}

#[cfg(test)]
mod tests {
    use super::*;

    const LAYOUT: Layout = Layout {
        scale: 1.0,
        text_right: 200.0,
        text_height: 16.0,
        header_height: 36.0,
        width_scale: 1.0,
        left: 14.0,
        top: 10.0,
        line_height: 16.0,
        pixel_width: 240,
        pixel_height: 60,
    };

    fn text() -> Vec<u8> {
        let mut image = vec![0; LAYOUT.bytes()];
        for row in 10..26 {
            for column in (14..200).filter(|column| column % 6 < 3) {
                image[(row * 240 + column) * CHANNELS..][..CHANNELS].fill(200);
            }
        }
        image
    }

    fn at(time: f64) -> Vec<u8> {
        let mut image = vec![1; LAYOUT.bytes()];
        assert!(flow(&LAYOUT, time, &text(), &mut image));
        image
    }

    fn center(image: &[u8]) -> (f64, f64, f64) {
        let (mut mass, mut x, mut y) = (0.0, 0.0, 0.0);
        for (index, pixel) in image.as_chunks::<CHANNELS>().0.iter().enumerate() {
            let value = f64::from(pixel[3]);
            mass += value;
            x += value * ((index % 240) as f64 - 119.5).abs();
            y += value * (index / 240) as f64;
        }
        (mass, x / mass, y / mass)
    }

    #[test]
    fn it_starts_as_the_text_itself() {
        assert!(at(0.0).iter().zip(text()).all(|(found, expected)| found.abs_diff(expected) <= 1));
    }

    #[test]
    fn it_gathers_in_the_middle_and_falls() {
        let [start, middle, end] = [0.0, 110.0, 200.0].map(|time| center(&at(time)));
        assert!(middle.1 < start.1 * 0.8 && end.1 < 8.0, "is not {start:?} {middle:?} {end:?}");
        assert!(middle.2 > start.2 && end.2 > start.2 + 12.0, "is not {start:?} {middle:?} {end:?}");
        assert!(end.0 < start.0);
    }

    #[test]
    fn it_softens_and_fades() {
        assert_eq!((look(0.0).blur, look(0.0).opacity, look(DURATION).opacity), (0.0, 1.0, 0.0));
        assert!((look(DURATION).blur - 2.4).abs() < 1e-12);
    }

    #[test]
    fn the_image_covers_the_header_and_what_is_below_it() {
        let text = |height: f64| Text { left: 14.0, right: 200.0, height, line_height: 17.0 };
        let [one, many] = [16.0, 64.0].map(|height| layout(240.0, 36.0, text(height), 2.0));
        assert_eq!((one.top, one.pixel_width, one.pixel_height, many.pixel_height), (9.5, 480, 120, 208));
        assert_eq!(layout(171.0, 27.0, text(16.0), 1.5).pixel_width, 257);
    }

    #[test]
    fn a_blur_spreads_without_adding_or_losing_ink() {
        let mut image = vec![0; 41 * 41 * CHANNELS];
        image[(20 * 41 + 20) * CHANNELS..][..CHANNELS].fill(255);
        let mut spare = image.clone();
        assert!(blur(41, 41, 1.0, &mut image, &mut spare));
        let value = |x: usize, y: usize| image[(y * 41 + x) * CHANNELS];
        assert_eq!((value(20, 20), value(19, 20), value(21, 20), value(20, 19), value(20, 21)), (41, 25, 25, 25, 25));
        assert_eq!(value(0, 0), 0);
    }

    #[test]
    fn unusable_input_is_refused() {
        let image = text();
        let mut target = image.clone();
        assert!(!flow(&LAYOUT, f64::NAN, &image, &mut target));
        assert!(!flow(&Layout { scale: 0.0, ..LAYOUT }, 1.0, &image, &mut target));
        assert!(!flow(&LAYOUT, 1.0, &image[4..], &mut target));
        assert!(!blur(3, 3, 1.0, &mut target, &mut image.clone()));
    }
}
