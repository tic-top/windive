const SPACING: f64 = 3.0;
const SAMPLES: f64 = 65_536.0;
const FLAT: f64 = 0.001;

pub type Point = (f64, f64);

pub const SMOOTHING: f64 = 1.0;

#[derive(Clone, Debug, PartialEq)]
pub struct Path {
    pub points: Vec<Point>,
    pub length: f64,
    pub tangent: Option<Point>,
}

pub fn distance(from: Point, to: Point) -> f64 {
    (to.0 - from.0).hypot(to.1 - from.1)
}

fn limited(tangent: Point, chord: f64) -> Point {
    let scale = (chord / tangent.0.hypot(tangent.1).max(FLAT)).min(1.0);
    (tangent.0 * scale, tangent.1 * scale)
}

pub fn smooth(points: &[Point], incoming: Option<Point>, strength: f64) -> Path {
    let mut route: Vec<Point> = Vec::with_capacity(points.len());
    for &point in points {
        if route.last() != Some(&point) {
            route.push(point);
        }
    }
    let total: f64 = route.windows(2).map(|pair| distance(pair[0], pair[1])).sum();
    let spacing = SPACING.max(total / SAMPLES);
    let mut path = Path { points: route.first().copied().into_iter().collect(), length: 0.0, tangent: incoming };
    for index in 1..route.len() {
        let (start, end) = (route[index - 1], route[index]);
        let next = route.get(index + 1).copied().unwrap_or(end);
        let chord = (end.0 - start.0, end.1 - start.1);
        let length = chord.0.hypot(chord.1);
        let entering = path.tangent.unwrap_or((0.0, 0.0));
        let before = chord.1 * entering.0 - chord.0 * entering.1;
        let after = chord.0 * (next.1 - end.1) - chord.1 * (next.0 - end.0);
        let straight = strength <= 0.0 || (before.abs() <= FLAT && after.abs() <= FLAT);
        let count = if straight { 1 } else { (length / spacing).ceil().clamp(1.0, 256.0) as u32 };
        let from = limited(path.tangent.unwrap_or((chord.0 * 0.5, chord.1 * 0.5)), length);
        let to = limited(((next.0 - start.0) * 0.5, (next.1 - start.1) * 0.5), length);
        let mut last = start;
        for step in 1..=count {
            let t = f64::from(step) / f64::from(count);
            let (t2, t3) = (t * t, t * (t * t));
            let blend = |start: f64, end: f64, chord: f64, from: f64, to: f64| {
                let line = start + chord * t;
                if strength <= 0.0 {
                    return line;
                }
                let curve = to * (t3 - t2)
                    + (end * ((t2 * 3.0) - (t3 + t3))
                        + (from * (t + (t3 - (t2 + t2))) + start * (((t3 + t3) - (t2 * 3.0)) + 1.0)));
                line + strength * (curve - line)
            };
            let point = (blend(start.0, end.0, chord.0, from.0, to.0), blend(start.1, end.1, chord.1, from.1, to.1));
            path.length += distance(last, point);
            path.points.push(point);
            last = point;
        }
        path.tangent = Some(to);
    }
    path
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_straight_stroke_keeps_its_points() {
        let path = smooth(&[(0.0, 0.0), (30.0, 0.0), (30.0, 0.0), (90.0, 0.0)], None, 1.0);
        assert_eq!(path.points, [(0.0, 0.0), (30.0, 0.0), (90.0, 0.0)]);
        assert_eq!((path.length, path.tangent), (90.0, Some((30.0, 0.0))));
    }

    #[test]
    fn a_corner_is_rounded_and_passes_through_every_point() {
        let corner = [(0.0, 0.0), (60.0, 0.0), (60.0, 60.0)];
        let path = smooth(&corner, None, 1.0);
        assert_eq!(path.points.len(), 41);
        assert!(corner.iter().all(|point| path.points.contains(point)));
        assert!(path.length > 120.0 && path.points.iter().any(|point| point.0 > 60.5));
        assert_eq!(smooth(&corner, None, 0.0).points, corner);
    }

    #[test]
    fn a_held_stroke_leaves_in_the_direction_it_arrived() {
        let first = smooth(&[(0.0, 0.0), (60.0, 0.0)], None, 1.0);
        let turned = smooth(&[(60.0, 0.0), (60.0, 60.0)], first.tangent, 1.0);
        assert!(turned.points[1].0 > 60.0);
        assert_eq!(smooth(&[(60.0, 0.0), (60.0, 60.0)], None, 1.0).points.len(), 2);
    }

    #[test]
    fn a_very_long_stroke_has_bounded_samples() {
        let zigzag: Vec<Point> = (0..2048).map(|index| (f64::from(index), f64::from(index % 2) * 3000.0)).collect();
        assert!(smooth(&zigzag, None, 1.0).points.len() < 70_000);
    }
}
