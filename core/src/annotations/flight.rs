use super::platter::{Canvas, Platter, Point, Rgba, dot_radius, mirrored, mirrored_rect};
use crate::motion::ease_smoothstep;

const SEGMENTS: usize = 64;
const ARRIVAL: f64 = 0.8;

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Origin {
    pub dot: Point,
    pub radius: f64,
    pub color: Rgba,
    pub platter: Option<Platter>,
}

#[derive(Clone, Debug, PartialEq)]
enum Shape {
    Lead { via: Point, lead: f64, lengths: Vec<f64> },
    Curve { near: Point, far: Point },
}

#[derive(Clone, Debug, PartialEq)]
pub struct Flight {
    start: Point,
    end: Point,
    shape: Shape,
    width: f64,
    rtl: bool,
}

fn along(via: Point, end: Point, u: f64) -> Point {
    let across = ease_smoothstep(u) + u * 2.7 * (1.0 - u) * (1.0 - u * 2.0);
    (via.0 + (end.0 - via.0) * across, via.1 + (end.1 - via.1) * ease_smoothstep(u))
}

impl Flight {
    pub fn new(origin: &Origin, end: Point, canvas: Canvas) -> Flight {
        let rtl = origin.platter.is_some_and(|platter| platter.rtl);
        let (start, end) = (mirrored(origin.dot, canvas.width, rtl), mirrored(end, canvas.width, rtl));
        let radius = origin.radius;
        let body = origin.platter.map(|platter| mirrored_rect(platter.body, canvas.width, rtl));
        let flight = |shape| Flight { start, end, shape, width: canvas.width, rtl };
        if let Some(body) = body {
            let via = (start.0.max(body.max_x() + radius), start.1);
            if via.0 + radius < end.0 {
                let lead = via.0 - start.0;
                let mut lengths = vec![lead];
                let mut previous = via;
                for index in 1..=SEGMENTS {
                    let next = along(via, end, index as f64 / SEGMENTS as f64);
                    lengths.push(lengths[index - 1] + (next.0 - previous.0).hypot(next.1 - previous.1));
                    previous = next;
                }
                return flight(Shape::Lead { via, lead, lengths });
            }
        }
        let (dx, dy) = (end.0 - start.0, end.1 - start.1);
        let reach = (radius * 5.0).min(dx.hypot(dy) * 0.3);
        let aside = body.is_none_or(|body| end.1 > body.max_y() || end.1 < body.y);
        let (near, far) = match body {
            Some(body) if !aside && end.0 < body.x => {
                let under = body.max_y() + reach;
                ((start.0 + reach * 0.4, under), (end.0, under))
            }
            _ if aside => ((start.0 + reach, start.1 + dy * 0.32), (end.0 - dx * 0.48, end.1)),
            _ => ((start.0 + dx * 0.32, start.1 + (radius * 3.0).min(reach)), (end.0 - dx * 0.32, start.1)),
        };
        let within =
            |(x, y): Point| (x.min(canvas.width - radius).max(radius), y.min(canvas.height - radius).max(radius));
        flight(Shape::Curve { near: within(near), far: within(far) })
    }

    pub fn at(&self, p: f64) -> Point {
        let t = (p / ARRIVAL).clamp(0.0, 1.0);
        let eased = ease_smoothstep(t * (t * 0.35 + 0.65));
        let point = match &self.shape {
            Shape::Curve { near, far } => {
                let v = 1.0 - eased;
                let axis = |a: f64, b: f64, c: f64, d: f64| {
                    a * v * v * v + b * 3.0 * v * v * eased + c * 3.0 * v * eased * eased + d * eased * eased * eased
                };
                (axis(self.start.0, near.0, far.0, self.end.0), axis(self.start.1, near.1, far.1, self.end.1))
            }
            Shape::Lead { via, lead, lengths } => {
                let travelled = eased * lengths[SEGMENTS];
                if travelled <= *lead {
                    (self.start.0 + travelled, self.start.1)
                } else if travelled >= lengths[SEGMENTS] {
                    self.end
                } else {
                    let index = lengths.partition_point(|&length| length < travelled);
                    let part = (travelled - lengths[index - 1]) / (lengths[index] - lengths[index - 1]);
                    along(*via, self.end, ((index - 1) as f64 + part) / SEGMENTS as f64)
                }
            }
        };
        mirrored(point, self.width, self.rtl)
    }

    pub fn leave(&self, origin: &Origin, end: Point) -> f64 {
        let Some(platter) = origin.platter else { return 0.0 };
        if platter.scale != 1.0 || platter.cover(platter.dot) >= 1.0 || platter.cover(end) != 1.0 {
            return 0.0;
        }
        let radius = dot_radius(platter.size);
        let clear = radius * 3.0 <= radius + platter.distance(end);
        let gone = |p: f64| {
            let point = self.at(p);
            if clear { radius + platter.distance(point) >= radius * 3.0 } else { platter.cover(point) == 1.0 }
        };
        let (mut low, mut high) = (0.0, ARRIVAL);
        for _ in 0..16 {
            let middle = (low + high) * 0.5;
            if gone(middle) {
                high = middle;
            } else {
                low = middle;
            }
        }
        high
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::inspection::geometry::Rect;

    const CANVAS: Canvas = Canvas { width: 800.0, height: 600.0 };

    fn origin(platter: bool) -> Origin {
        let body = Rect::new(100.0, 100.0, 120.0, 40.0);
        let platter = platter.then(|| Platter {
            body,
            dot: (230.0, 120.0),
            emerging: true,
            size: 20.0,
            scale: 1.0,
            ..Platter::default()
        });
        Origin { dot: (230.0, 120.0), radius: 8.5, color: [0.0; 4], platter }
    }

    #[test]
    fn every_path_starts_at_the_dot_and_arrives_at_four_fifths() {
        for platter in [false, true] {
            for end in [(600.0, 120.0), (600.0, 400.0), (50.0, 130.0), (240.0, 121.0), (30.0, 20.0)] {
                let flight = Flight::new(&origin(platter), end, CANVAS);
                assert_eq!(flight.at(0.0), (230.0, 120.0), "{end:?}");
                let arrived = flight.at(0.8);
                assert!((arrived.0 - end.0).hypot(arrived.1 - end.1) < 1e-9, "{end:?} {arrived:?}");
            }
        }
    }

    #[test]
    fn a_target_beside_the_platter_is_left_in_a_straight_line() {
        let flight = Flight::new(&origin(true), (600.0, 400.0), CANVAS);
        assert!(matches!(flight.shape, Shape::Lead { .. }));
        let back = Flight::new(&origin(true), (50.0, 130.0), CANVAS);
        assert!(back.at(0.4).1 > 140.0);
    }

    #[test]
    fn the_dot_leaves_the_platter_before_it_arrives() {
        let end = (600.0, 400.0);
        let from = origin(true);
        let flight = Flight::new(&from, end, CANVAS);
        let leave = flight.leave(&from, end);
        assert!(leave > 0.0 && leave < 0.8);
        assert!(from.platter.unwrap().distance(flight.at(leave)) >= 17.0);
        assert_eq!(flight.leave(&origin(false), end), 0.0);
    }
}
