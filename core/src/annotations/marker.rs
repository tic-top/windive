use std::ops::Range;

use super::motion::Point;

const DETAIL: i64 = 4;
const CORNERS: usize = 13;
const EACH: u64 = 0x1111_1111_1111_1111;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Marker {
    pub x: f64,
    pub y: f64,
    corners: [f64; 8],
    placed: u64,
}

#[derive(Clone, Copy, Debug)]
pub struct Outline {
    points: [Point; CORNERS],
    count: usize,
}

fn corners(at: Point, angle: f64, width: f64) -> [Point; 4] {
    let (thick, tall) = ((width * 0.015).max(0.5), width * 0.5);
    let (sin, cos) = angle.sin_cos();
    [(-thick, -tall), (thick, -tall), (thick, tall), (-thick, tall)]
        .map(|(x, y)| (at.0 + (x * cos - y * sin), at.1 + (x * sin + y * cos)))
}

impl Outline {
    fn hull(parts: &[&[Point]]) -> Outline {
        let mut sorted = [(0.0, 0.0); CORNERS];
        let mut total = 0;
        for point in parts.iter().flat_map(|part| part.iter()) {
            sorted[total] = *point;
            total += 1;
        }
        let sorted = &mut sorted[..total];
        sorted.sort_unstable_by(|a, b| a.0.total_cmp(&b.0).then(a.1.total_cmp(&b.1)));
        let mut hull = Outline { points: [(0.0, 0.0); CORNERS], count: 0 };
        for upper in [false, true] {
            let floor = hull.count;
            for index in 0..total {
                let point = sorted[if upper { total - 1 - index } else { index }];
                while hull.count >= floor + 2 {
                    let (a, b) = (hull.points[hull.count - 2], hull.points[hull.count - 1]);
                    if (b.0 - a.0) * (point.1 - a.1) - (b.1 - a.1) * (point.0 - a.0) > 0.0 {
                        break;
                    }
                    hull.count -= 1;
                }
                hull.points[hull.count] = point;
                hull.count += 1;
            }
            hull.count -= 1;
        }
        hull
    }

    pub fn moved(mut self, dx: f64, dy: f64) -> Outline {
        for point in &mut self.points[..self.count] {
            *point = (point.0 + dx, point.1 + dy);
        }
        self
    }

    fn rows(&self) -> (f64, f64) {
        let rows = self.points[..self.count].iter().map(|point| point.1);
        rows.fold((f64::INFINITY, f64::NEG_INFINITY), |(top, bottom), y| (top.min(y), bottom.max(y)))
    }

    fn sides(&self) -> Sides {
        let mut sides = Sides { edges: [Side::default(); CORNERS], count: self.count };
        for (index, side) in sides.edges[..self.count].iter_mut().enumerate() {
            let (from, to) = (self.points[(index + self.count - 1) % self.count], self.points[index]);
            *side = Side { from, to, top: from.1.min(to.1), bottom: from.1.max(to.1) };
        }
        sides
    }
}

#[derive(Clone, Copy, Debug, Default)]
struct Side {
    from: Point,
    to: Point,
    top: f64,
    bottom: f64,
}

struct Sides {
    edges: [Side; CORNERS],
    count: usize,
}

impl Sides {
    fn spans(&self, row: i64, limit: i64) -> [(i64, i64); 4] {
        let mut spans = [(limit, 0); 4];
        for &Side { from, to, top, bottom } in &self.edges[..self.count] {
            if bottom <= row as f64 || top >= (row + 1) as f64 {
                continue;
            }
            for (part, span) in spans.iter_mut().enumerate() {
                let y = row as f64 + (part as f64 + 0.5) * 0.25;
                if y >= top && y < bottom {
                    let x = from.0 + (y - from.1) / (to.1 - from.1) * (to.0 - from.0);
                    let edge = (x * DETAIL as f64 - 0.5).ceil() as i64;
                    *span = (span.0.min(edge), span.1.max(edge));
                }
            }
        }
        spans.map(|span| (span.0.clamp(0, limit), span.1.clamp(0, limit)))
    }
}

fn bits((from, to): (i64, i64), column: i64) -> u16 {
    let (from, to) = ((from - column * DETAIL).clamp(0, DETAIL), (to - column * DETAIL).clamp(0, DETAIL));
    if from < to { ((1 << to) - 1) & !((1 << from) - 1) } else { 0 }
}

pub fn cover(
    outline: &Outline,
    before: &Outline,
    width: i64,
    height: i64,
    mut put: impl FnMut(Range<usize>, usize, u16),
) {
    let (top, bottom) = outline.rows();
    let (outline, before) = (outline.sides(), before.sides());
    for row in (top.floor().max(0.0) as i64)..(bottom.ceil().min(height as f64) as i64) {
        let (filled, taken) = (outline.spans(row, width * DETAIL), before.spans(row, width * DETAIL));
        let reach = |spans: &[(i64, i64); 4]| {
            let from = spans.iter().map(|span| span.0).min().unwrap_or(0) / DETAIL;
            (from, (spans.iter().map(|span| span.1).max().unwrap_or(0) + DETAIL - 1) / DETAIL)
        };
        let (first, last) = reach(&filled);
        let (skip, again) = reach(&taken);
        let whole = filled.iter().map(|span| (span.0 + DETAIL - 1) / DETAIL).max().unwrap_or(0)
            ..filled.iter().map(|span| span.1 / DETAIL).min().unwrap_or(0);
        let mut column = first;
        while column < last {
            let until = if column < skip { whole.end.min(skip) } else { whole.end };
            if whole.contains(&column) && !(skip..again).contains(&column) {
                put(column as usize..until as usize, row as usize, u16::MAX);
                column = until;
                continue;
            }
            let mask = (0..4)
                .fold(0, |mask, part| mask | (bits(filled[part], column) & !bits(taken[part], column)) << (part * 4));
            if mask != 0 {
                put(column as usize..column as usize + 1, row as usize, mask);
            }
            column += 1;
        }
    }
}

pub fn spread(mask: u16) -> u64 {
    let mut each = u64::from(mask);
    for (shift, keep) in
        [(24, 0x0000_00ff_0000_00ff), (12, 0x000f_000f_000f_000f), (6, 0x0303_0303_0303_0303), (3, EACH)]
    {
        each = (each | (each << shift)) & keep;
    }
    each
}

pub fn layer(cell: u64, each: u64) -> u64 {
    let full = cell & (cell >> 1) & (cell >> 2) & (cell >> 3) & EACH;
    cell + (each & !full)
}

pub fn levels(alpha: u8) -> [u32; 16] {
    let mut levels = [0; 16];
    for count in 1..16 {
        let below: u32 = levels[count - 1];
        levels[count] = below + ((255 - below) * u32::from(alpha) + 127) / 255;
    }
    levels
}

pub fn shade(cell: u64, levels: &[u32; 16]) -> u8 {
    if cell == (cell & 0xf) * EACH {
        return levels[(cell & 0xf) as usize] as u8;
    }
    let sum: u32 = (0..16).map(|sample| levels[(cell >> (4 * sample) & 0xf) as usize]).sum();
    ((sum + 8) >> 4) as u8
}

impl Marker {
    pub fn new(at: Point) -> Marker {
        Marker { x: at.0, y: at.1, ..Marker::default() }
    }

    pub fn aim(&mut self, angle: f64, width: f64) {
        self.place(corners((self.x, self.y), angle, width));
    }

    fn place(&mut self, corners: [Point; 4]) {
        for (slot, value) in self.corners.iter_mut().zip(corners.iter().flat_map(|corner| [corner.0, corner.1])) {
            *slot = value;
        }
        self.placed = 1;
    }

    pub fn move_to(&mut self, to: Point, width: f64) -> Option<(Outline, Outline)> {
        if to == (self.x, self.y) {
            return None;
        }
        let angle = (to.1 - self.y).atan2(to.0 - self.x);
        let mut before = [(0.0, 0.0); 4];
        for (corner, pair) in before.iter_mut().zip(self.corners.as_chunks::<2>().0) {
            *corner = (pair[0], pair[1]);
        }
        let before = if self.placed == 1 { &before[..] } else { &[] };
        let (start, end) = (corners((self.x, self.y), angle, width), corners(to, angle, width));
        let outline = Outline::hull(&[before, &start, &end]);
        let before = if before.is_empty() {
            Outline { points: [(0.0, 0.0); CORNERS], count: 0 }
        } else {
            Outline::hull(&[before])
        };
        self.place(end);
        (self.x, self.y) = to;
        Some((outline, before))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn painted(route: &[Point], width: f64) -> Vec<u64> {
        let mut cells = vec![0; 60 * 40];
        let mut marker = Marker::new(route[0]);
        for &to in &route[1..] {
            if let Some((outline, before)) = marker.move_to(to, width) {
                cover(&outline, &before, 60, 40, |x, y, mask| {
                    cells[y * 60..][x].iter_mut().for_each(|cell| *cell = layer(*cell, spread(mask)));
                });
            }
        }
        cells
    }

    #[test]
    fn a_marker_ends_flat_and_joins_without_a_seam() {
        let cells = painted(&[(10.0, 20.0), (20.3, 20.0), (30.1, 20.0), (40.0, 20.0)], 10.0);
        for (y, row) in cells.chunks(60).enumerate() {
            for (x, &cell) in row.iter().enumerate() {
                let inside = (15..25).contains(&y) && (10..40).contains(&x);
                let half = match x {
                    9 => 0x1100_1100_1100_1100,
                    40 => 0x0011_0011_0011_0011,
                    _ => 0,
                };
                let expected = if inside { EACH } else { half * u64::from((15..25).contains(&y)) };
                assert_eq!(cell, expected, "{x},{y}");
            }
        }
    }

    #[test]
    fn a_crossing_is_darker() {
        let cells = painted(&[(10.0, 10.0), (40.0, 10.0), (40.0, 30.0), (20.0, 30.0), (20.0, 2.0)], 6.0);
        let levels = levels(153);
        assert_eq!(shade(cells[10 * 60 + 30], &levels), 153);
        assert_eq!(shade(cells[10 * 60 + 20], &levels), 214);
    }

    #[test]
    fn layers_stop_at_fifteen() {
        assert_eq!((0..40).fold(0, |cell, _| layer(cell, spread(0x8001))), 0xf000_0000_0000_000f);
    }
}
