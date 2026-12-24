use std::f64::consts::PI;

use super::keyframes::{Curve, Track, line};

pub const WIDTH: f64 = 600.0;
pub const HEIGHT: f64 = 300.0;
pub const TILES: usize = 7;
pub const APP: usize = 5;
const TILE: f64 = 62.0;
const STEP: f64 = 67.0;
const EDGE: f64 = 8.5;
const STARTS: [f64; TILES - 1] = [8.5, 75.5, 142.5, 209.5, 276.5, 343.5];
const FULL: f64 = 516.0;
const REACH: f64 = 201.0;
const ROOM: f64 = 588.0;
const SPREAD: f64 = f64::from_bits(0x3FE0_907D_C193_0690);
const BOUNCE_TIME: f64 = 0.35;
const LABEL_RISE: f64 = 35.0;
const LABEL_TAIL: f64 = 6.0;
const LABEL_RADIUS: f64 = 13.0;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Rect {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

impl Rect {
    fn contains(&self, x: f64, y: f64) -> bool {
        x >= self.x && x < self.x + self.width && y >= self.y && y < self.y + self.height
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Dock {
    pub scale: f64,
    pub smallest: f64,
    pub largest: f64,
    pub bounds: Rect,
    pub tiles: [Rect; TILES],
    pub separator: f64,
    pub tracking: Rect,
    pub hovered: i32,
    pub magnified: bool,
}

struct Lens {
    centre: Option<f64>,
    amplitude: f64,
}

impl Lens {
    fn at(&self, unit: f64) -> f64 {
        let Some(centre) = self.centre else { return unit };
        let away = (unit - centre) / REACH;
        let bend = if away < -1.0 { -1.0 } else { (away.min(1.0) * PI * 0.5).sin() };
        unit + self.amplitude * bend
    }
}

pub fn dock(approach: f64, tile: f64, large: f64, magnify: bool, pointer: Option<(f64, f64)>) -> Dock {
    let tile = tile.clamp(16.0, 128.0);
    let growth = if magnify { (large.min(128.0) / tile).max(1.0) } else { 1.0 };
    let amplitude = (growth - 1.0) * TILE / SPREAD;
    let widest = ROOM / (amplitude + amplitude + FULL);
    let wanted = tile / TILE;
    let scale = if widest < wanted { widest } else { wanted };
    let smallest = scale * TILE;
    let largest = growth * smallest;
    let units = (1.0 - approach) * -TILE + FULL;
    let left = (WIDTH - units * scale) * 0.5;
    let shell = Rect { x: left, y: scale * -41.5 + 150.0, width: units * scale, height: scale * 83.0 };
    let bottom = scale * 31.0 + 150.0;
    let top = (bottom - largest).min(shell.y);
    let tracking = Rect { x: left, y: top, width: shell.width, height: shell.y + shell.height - top };
    let end = units - EDGE;
    let inside = pointer.filter(|(x, y)| tracking.contains(*x, *y));
    let centre = inside.map(|(x, _)| ((x - left) / scale).max(EDGE).min(end)).filter(|_| amplitude > 0.0);
    let lens = Lens { centre, amplitude };
    let place = |unit: f64| left + scale * lens.at(unit);
    let gap = scale * 5.0 * 0.5;
    let last = end - STEP;
    let mut tiles = [Rect::default(); TILES];
    for (index, tile) in tiles.iter_mut().enumerate() {
        let start = STARTS.get(index).copied().unwrap_or(last);
        let x = gap + place(start);
        let size = place(start + STEP) - gap - x;
        *tile = Rect { x, y: bottom - size, width: if index == APP { approach * size } else { size }, height: size };
    }
    let margin = scale * EDGE;
    let begin = place(EDGE) - margin;
    let bounds = Rect { x: begin, width: margin + place(end) - begin, ..shell };
    let hovered = inside.and_then(|(x, y)| {
        tiles.iter().position(|tile| {
            tile.x - gap <= x && x < gap + (tile.x + tile.width) && y >= tile.y.min(bounds.y)
        })
    });
    Dock {
        scale,
        smallest,
        largest,
        bounds,
        tiles,
        separator: place(last - 14.0),
        tracking: if centre.is_some() { tracking } else { shell },
        hovered: hovered.map_or(-1, |index| index as i32),
        magnified: centre.is_some(),
    }
}

pub fn bounce(elapsed: f64, tile: f64, reduce_motion: bool) -> f64 {
    let keys = [line(0.0, BOUNCE_TIME, Curve::Straight), line(1.0, BOUNCE_TIME, Curve::Straight)];
    let value = if elapsed.is_nan() { 1.0 } else { Track { from: 1.0, keys: &keys }.at(elapsed) };
    let height = if reduce_motion { 4.0 } else { tile * 0.21 + 4.0 };
    height * (value * value - 1.0)
}

pub fn magnify_seconds(dock: &Dock) -> f64 {
    ((dock.largest - dock.smallest) * 0.5).ln_1p() * 0.042 + 0.001
}

pub fn label_offset(dock: &Dock, tile: usize) -> f64 {
    dock.tiles.get(tile).map_or(0.0, |tile| (dock.bounds.y - tile.y).min(0.0) - LABEL_RISE)
}

pub fn label_tail(area: Rect) -> [(f64, f64); 7] {
    let middle = area.x + area.width / 2.0;
    let edge = area.y + area.height - LABEL_TAIL;
    let tip = edge + LABEL_TAIL;
    [
        (middle - 12.0, edge),
        (middle - 5.0, edge),
        (middle - 2.0, tip),
        (middle, tip),
        (middle + 2.0, tip),
        (middle + 5.0, edge),
        (middle + 12.0, edge),
    ]
}

pub fn label_radius() -> f64 {
    LABEL_RADIUS
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_dock_without_a_pointer_is_flat_and_centred() {
        let flat = dock(1.0, 62.0, 128.0, false, None);
        assert_eq!((flat.scale, flat.bounds.x, flat.bounds.width, flat.hovered, flat.magnified), (1.0, 42.0, 516.0, -1, false));
        assert!(flat.tiles.iter().all(|tile| tile.width == 62.0 && tile.y == 119.0));
        assert_eq!(label_offset(&flat, 5), -45.5);
    }

    #[test]
    fn a_bounce_leaves_the_floor_once_and_returns() {
        assert_eq!([0.0, 0.7, f64::NAN].map(|time| bounce(time, 62.0, false)), [0.0; 3]);
        assert_eq!((bounce(0.35, 62.0, false), bounce(0.35, 62.0, true)), (-17.02, -4.0));
    }
}
