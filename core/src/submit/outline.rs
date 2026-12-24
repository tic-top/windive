use std::f64::consts::{FRAC_PI_2, TAU};

use crate::motion::ease_smoothstep;
use crate::visual::blossom::{LOBE_PHASE, petal_edge};

use super::droplet::Droplet;

pub const POINTS: usize = 256;

const SHOULDER: f64 = 40.0;
const DIP_REACH: f64 = 20.0;
const DIP_FLAT: f64 = 14.0;
const NECK_REACH: f64 = 28.0;
const NECK_FLAT: f64 = 5.0;
const FILLET_GAP: f64 = 2.4;
const FILLET_SCALE: f64 = 12.0;
const FILLET_GROWTH: f64 = 15.0;
const FILLET: f64 = 1.2;
const LEAST_FILLET: f64 = 0.1;
const PETAL_BLEND: f64 = 0.35;
const CURVE_STEPS: u32 = 16;
const ARC_STEPS: u32 = 8;
const HALF_SWEEP_STEPS: u32 = 84;
const CONTOUR_STEPS: u32 = 168;

type Point = (f64, f64);

struct Outline<'a> {
    points: &'a mut [Point],
    count: usize,
}

impl Outline<'_> {
    fn add(&mut self, point: Point) {
        if let Some(slot) = self.points.get_mut(self.count) {
            *slot = point;
            self.count += 1;
        }
    }

    fn curve(&mut self, from: Point, first: Point, second: Point, to: Point) {
        for step in 1..=CURVE_STEPS {
            let t = f64::from(step) / f64::from(CURVE_STEPS);
            let s = 1.0 - t;
            let blend = |a: f64, b: f64, c: f64, d: f64| {
                s * s * s * a + 3.0 * s * s * t * b + 3.0 * s * t * t * c + t * t * t * d
            };
            self.add((blend(from.0, first.0, second.0, to.0), blend(from.1, first.1, second.1, to.1)));
        }
    }
}

fn petal(from_petal: f64, petals: f64) -> f64 {
    1.0 + (petal_edge(from_petal) - 1.0) * petals
}

fn dip(outline: &mut Outline, lift: f64) {
    outline.curve((-SHOULDER, 0.0), (-DIP_REACH, 0.0), (-DIP_FLAT, -lift), (0.0, -lift));
    outline.curve((0.0, -lift), (DIP_FLAT, -lift), (DIP_REACH, 0.0), (SHOULDER, 0.0));
}

fn neck(outline: &mut Outline, droplet: &Droplet) {
    let base = -droplet.lift;
    let radius = droplet.radius;
    let closeness = ((FILLET_GAP - droplet.gap) / FILLET_SCALE).tanh();
    let fillet = (closeness * (FILLET_SCALE * closeness + FILLET_GROWTH) + FILLET).max(LEAST_FILLET);
    let center = radius + droplet.gap;
    let (reach, height) = (radius + fillet, center - fillet);
    let half = (reach * reach - height * height).max(0.0).sqrt();
    let turn = height.atan2(half) + FRAC_PI_2;
    outline.curve((-SHOULDER, 0.0), (-NECK_REACH, 0.0), (-half - NECK_FLAT, base), (-half, base));
    let fillet_point = |side: f64, angle: f64| {
        let (sin, cos) = angle.sin_cos();
        (side * (half - fillet * sin), base + fillet - fillet * cos)
    };
    for step in 1..=ARC_STEPS {
        outline.add(fillet_point(-1.0, turn * f64::from(step) / f64::from(ARC_STEPS)));
    }
    for step in 1..2 * HALF_SWEEP_STEPS {
        let angle = turn * (1.0 - f64::from(step) / f64::from(HALF_SWEEP_STEPS));
        let blend = ease_smoothstep(((turn - angle.abs()) / PETAL_BLEND).min(1.0)) * droplet.petals;
        let edge = radius * petal(angle, blend);
        let (sin, cos) = angle.sin_cos();
        outline.add((-sin * edge, base + center + cos * edge));
    }
    for step in (0..=ARC_STEPS).rev() {
        outline.add(fillet_point(1.0, turn * f64::from(step) / f64::from(ARC_STEPS)));
    }
    outline.curve((half, base), (half + NECK_FLAT, base), (NECK_REACH, 0.0), (SHOULDER, 0.0));
}

fn shrink(points: &mut [Point], inset: f64) {
    let Some(&last) = points.last() else { return };
    let mut before = points[0];
    for index in 0..points.len() {
        let here = points[index];
        let after = points.get(index + 1).copied().unwrap_or(last);
        let (x, y) = (after.0 - before.0, after.1 - before.1);
        let length = x.hypot(y);
        if length > 0.0 {
            points[index] = (here.0 + inset * y / length, here.1 - inset * x / length);
        }
        before = here;
    }
}

pub fn contour(droplet: &Droplet, inset: f64, points: &mut [Point]) -> usize {
    if !droplet.visible || droplet.attached {
        return 0;
    }
    let mut outline = Outline { points, count: 0 };
    let radius = droplet.radius - inset;
    for step in 0..CONTOUR_STEPS {
        let angle = droplet.turn + TAU * f64::from(step) / f64::from(CONTOUR_STEPS);
        let edge = radius * petal(angle - droplet.turn - LOBE_PHASE, droplet.petals);
        let (sin, cos) = angle.sin_cos();
        outline.add((cos * edge, droplet.top + droplet.radius + sin * edge));
    }
    outline.count
}

pub fn header_edge(droplet: &Droplet, inset: f64, points: &mut [Point]) -> usize {
    if !droplet.attached && droplet.lift <= 0.0 {
        return 0;
    }
    let mut outline = Outline { points, count: 0 };
    outline.add((-SHOULDER, 0.0));
    if droplet.attached {
        neck(&mut outline, droplet);
    } else {
        dip(&mut outline, droplet.lift);
    }
    let count = outline.count;
    shrink(&mut points[..count], inset);
    count
}

#[cfg(test)]
mod tests {
    use super::super::droplet::droplet;
    use super::*;

    fn traced(elapsed: f64, inset: f64) -> Vec<Point> {
        let mut points = [(0.0, 0.0); POINTS];
        let count = header_edge(&droplet(elapsed), inset, &mut points);
        points[..count].to_vec()
    }

    #[test]
    fn it_joins_the_header_at_both_shoulders_in_every_frame() {
        let mut shown = 0;
        for step in 0..1200 {
            let points = traced(f64::from(step) / 1000.0, 0.0);
            let (Some(first), Some(last)) = (points.first(), points.last()) else { continue };
            assert!(points.len() < POINTS);
            assert_eq!((*first, *last), ((-SHOULDER, 0.0), (SHOULDER, 0.0)));
            for pair in points.windows(2) {
                let step = (pair[1].0 - pair[0].0).hypot(pair[1].1 - pair[0].1);
                assert!(step < 6.0, "a jump of {step}");
            }
            for ((x, y), (other_x, other_y)) in points.iter().zip(points.iter().rev()) {
                assert!((x + other_x).abs() < 1e-9 && (y - other_y).abs() < 1e-9);
            }
            shown += 1;
        }
        assert!(shown > 500, "{shown}");
    }

    #[test]
    fn it_reaches_the_droplet_while_attached_and_dips_after() {
        let attached = droplet(0.25);
        let lowest = traced(0.25, 0.0).iter().map(|point| point.1).fold(f64::MIN, f64::max);
        assert!(attached.attached && lowest > attached.top + attached.radius);
        assert!(!droplet(0.42).attached);
        let highest = traced(0.42, 0.0).iter().map(|point| point.1).fold(f64::MAX, f64::min);
        assert!((highest + droplet(0.42).lift).abs() < 1e-9);
        assert!(traced(0.05, 0.0).is_empty() && traced(2.0, 0.0).is_empty());
    }

    #[test]
    fn the_free_droplet_is_a_flower_under_the_header() {
        let mut points = [(0.0, 0.0); POINTS];
        assert_eq!(contour(&droplet(0.25), 0.0, &mut points), 0);
        let rest = droplet(f64::NAN);
        assert_eq!(contour(&rest, 0.0, &mut points), CONTOUR_STEPS as usize);
        let reach = |point: &Point| point.0.hypot(point.1 - rest.top - rest.radius);
        let shown = &points[..CONTOUR_STEPS as usize];
        let (least, most) = shown.iter().map(reach).fold((f64::MAX, 0.0_f64), |(a, b), c| (a.min(c), b.max(c)));
        assert!(least < 13.0 && (13.99..14.01).contains(&most), "{least} {most}");
        let lowest = shown.iter().max_by(|a, b| a.1.total_cmp(&b.1)).unwrap();
        assert!(lowest.0.abs() < 0.3, "{lowest:?}");
    }

    #[test]
    fn an_inset_moves_the_edge_into_the_header() {
        let (edge, inner) = (traced(0.42, 0.0), traced(0.42, 1.0));
        assert!(edge.iter().zip(&inner).all(|(edge, inner)| inner.1 < edge.1));
    }
}
