use std::f64::consts::{FRAC_PI_2, PI, TAU};

use super::motion::{Frame, Node};
use super::{List, Vector, unit};

const AXIS: f64 = 0.8377580409572782;
const WING_SPREAD: f64 = 0.4886921905584123;
const WING_LENGTH: f64 = 10.5;
const TUCKED_LENGTH: f64 = 5.4;
const NOTCH_BEND: f64 = 0.4537856055185257;
const TRAIL_TOLERANCE: f64 = 0.12;
const TRAIL_SPLITS: u32 = 3;

type Kept = List<Node, { (1 << TRAIL_SPLITS) + 1 }>;

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Element {
    Move(Vector),
    Line(Vector),
    Cubic(Vector, Vector, Vector),
    Close,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Affine {
    pub a: f64,
    pub b: f64,
    pub c: f64,
    pub d: f64,
}

impl Affine {
    fn then(self, next: Self) -> Self {
        Self {
            a: self.a * next.a + self.b * next.c,
            b: self.a * next.b + self.b * next.d,
            c: self.c * next.a + self.d * next.c,
            d: self.c * next.b + self.d * next.d,
        }
    }

    fn apply(self, point: Vector) -> Vector {
        Vector { x: self.a * point.x + self.c * point.y, y: self.b * point.x + self.d * point.y }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Look {
    pub border: f64,
    pub shadow_drop: f64,
    pub shadow_radius: f64,
    pub shadow_opacity: f64,
    pub reveal: f64,
}

pub const LOOK: Look = Look { border: 1.25, shadow_drop: 1.3125, shadow_radius: 1.15, shadow_opacity: 0.34, reveal: 0.22 };

fn direction(angle: f64) -> Vector {
    Vector { x: angle.cos(), y: angle.sin() }
}

struct Pen<'a> {
    draw: &'a mut dyn FnMut(Element),
    transform: Affine,
    drawing: bool,
}

impl<'a> Pen<'a> {
    fn new(transform: Affine, draw: &'a mut dyn FnMut(Element)) -> Self {
        Self { draw, transform, drawing: false }
    }

    fn start(&mut self, point: Vector) {
        (self.draw)(Element::Move(self.transform.apply(point)));
        self.drawing = true;
    }

    fn line(&mut self, point: Vector) {
        (self.draw)(Element::Line(self.transform.apply(point)));
    }

    fn close(&mut self) {
        (self.draw)(Element::Close);
        self.drawing = false;
    }

    fn arc(&mut self, center: Vector, radius: f64, start: f64, end: f64) {
        let first = center + direction(start).scaled(radius);
        if self.drawing { self.line(first) } else { self.start(first) }
        let pieces = ((end - start) / FRAC_PI_2).ceil().max(1.0);
        let sweep = (end - start) / pieces;
        let reach = radius * (4.0 / 3.0) * (sweep / 4.0).tan();
        for piece in 0..pieces as usize {
            let from = direction(start + sweep * piece as f64);
            let to = direction(start + sweep * (piece + 1) as f64);
            (self.draw)(Element::Cubic(
                self.transform.apply(center + from.scaled(radius) + Vector { x: -from.y, y: from.x }.scaled(reach)),
                self.transform.apply(center + to.scaled(radius) - Vector { x: -to.y, y: to.x }.scaled(reach)),
                self.transform.apply(center + to.scaled(radius)),
            ));
        }
    }
}

pub fn arrow_radius(morph: f64) -> f64 {
    let round = unit(morph);
    round * (round * 1.839999999999999) * (3.0 - (round + round)) + 3.45
}

fn body(pen: &mut Pen, morph: f64, tucked: f64, inset: f64) {
    let radius = arrow_radius(morph) - inset;
    let sharp = 1.0 - morph.min(1.0);
    if sharp == 0.0 {
        pen.arc(Vector::ZERO, radius, 0.0, TAU);
        return pen.close();
    }
    let open = 1.0 - tucked;
    let spread = WING_SPREAD * open;
    let length = (WING_LENGTH + (TUCKED_LENGTH - WING_LENGTH) * tucked) * sharp;
    let bend = NOTCH_BEND * open * sharp;
    let notch = length * spread.cos() - length * spread.sin() * bend.tan();
    let wing = |angle: f64| direction(AXIS + angle).scaled(length);
    pen.arc(Vector::ZERO, radius, AXIS + spread + FRAC_PI_2, AXIS - spread + PI + FRAC_PI_2);
    pen.arc(wing(-spread), radius, AXIS - spread - FRAC_PI_2, AXIS + bend);
    pen.line(direction(AXIS).scaled(notch + radius / bend.cos()));
    pen.arc(wing(spread), radius, AXIS - bend, AXIS + spread + FRAC_PI_2);
    pen.close();
}

pub fn squash(press: f64, stretch: f64, axis: Vector) -> Affine {
    let bend = (press * 0.4363323129985824).cos() + -1.0;
    let (across, along) = (0.63, 0.7765951326141569);
    let mixed = bend * across * along;
    let tilt = Affine {
        a: bend * across * across + 1.0,
        b: mixed,
        c: mixed,
        d: bend * along * along + 1.0,
    };
    let shear = axis.y * (axis.x * stretch);
    tilt.then(Affine {
        a: (axis.x * axis.x + -0.38) * stretch + 1.0,
        b: shear,
        c: shear,
        d: stretch * (axis.y * axis.y + -0.38) + 1.0,
    })
}

pub fn arrow(frame: &Frame, degrees: f64, inset: f64, draw: &mut dyn FnMut(Element)) {
    let (sin, cos) = (degrees * PI / 180.0).sin_cos();
    let turned = Affine { a: cos, b: sin, c: -sin, d: cos };
    let scale = Affine { a: frame.scale, b: 0.0, c: 0.0, d: frame.scale };
    let transform = turned.then(squash(frame.press, frame.stretch, frame.axis)).then(scale);
    body(&mut Pen::new(transform, draw), frame.morph, frame.tucked, inset / frame.scale);
}

fn split(nodes: &[Node], mut first: usize, last: usize, mut splits: u32, kept: &mut Kept) {
    while splits > 0 {
        splits -= 1;
        let (from, to) = (nodes[first], nodes[last]);
        let span = to.point - from.point;
        let square = (span.x * span.x + span.y * span.y).max(1e-10);
        let mut worst = None;
        let mut error = TRAIL_TOLERANCE;
        for (index, node) in nodes.iter().enumerate().take(last).skip(first + 1) {
            let offset = node.point - from.point;
            let along = unit((span.x * offset.x + span.y * offset.y) / square);
            let expected = from.radius + (to.radius - from.radius) * along;
            let distance = (offset - span.scaled(along)).length() + (expected - node.radius).abs();
            if error < distance {
                error = distance;
                worst = Some(index);
            }
        }
        let Some(middle) = worst else { break };
        split(nodes, first, middle, splits, kept);
        first = middle;
    }
    kept.push(nodes[last]);
}

fn simplified(nodes: &[Node]) -> Kept {
    if nodes.len() < 3 {
        return nodes.iter().copied().collect();
    }
    let mut kept = Kept::default();
    kept.push(nodes[0]);
    split(nodes, 0, nodes.len() - 1, TRAIL_SPLITS, &mut kept);
    kept
}

pub fn trail(nodes: &[Node], scale: f64, inset: f64, draw: &mut dyn FnMut(Element)) {
    let mut pen = Pen::new(Affine { a: 1.0, b: 0.0, c: 0.0, d: 1.0 }, draw);
    let mut previous: Option<Node> = None;
    for node in simplified(nodes).iter() {
        let point = node.point.scaled(scale);
        let radius = node.radius * scale - inset;
        if radius <= 0.0 {
            previous = None;
            continue;
        }
        pen.arc(point, radius, 0.0, TAU);
        pen.close();
        if let Some(before) = previous {
            let across = point - before.point;
            let distance = across.length();
            if (before.radius - radius).abs() < distance {
                let heading = across.y.atan2(across.x);
                let open = ((before.radius - radius) / distance).acos();
                let (left, right) = (direction(heading - open), direction(heading + open));
                pen.start(before.point + left.scaled(before.radius));
                pen.line(point + left.scaled(radius));
                pen.line(point + right.scaled(radius));
                pen.line(before.point + right.scaled(before.radius));
                pen.close();
            }
        }
        previous = Some(Node { point, radius });
    }
}

pub fn ring(progress: f64) -> (f64, f64, f64) {
    let grown = progress * (2.0 - progress);
    let left = 1.0 - progress;
    ((grown * 9.0 + 2.5) * 1.25, grown * -0.45 + 1.25, (left + left).exp_m1() * 0.8 / 2.0_f64.exp_m1())
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ends(morph: f64, tucked: f64, inset: f64) -> Vec<Vector> {
        let mut ends = Vec::new();
        let frame = Frame { morph, tucked, scale: 1.0, ..Frame::default() };
        arrow(&frame, 0.0, inset, &mut |element| match element {
            Element::Move(point) | Element::Line(point) | Element::Cubic(_, _, point) => ends.push(point),
            Element::Close => {}
        });
        ends
    }

    #[test]
    fn arrow_outline_turns_one_way_apart_from_its_notch() {
        for morph in 0..=10 {
            for tucked in 0..=10 {
                let (morph, tucked) = (morph as f64 / 10.0, tucked as f64 / 10.0);
                let points = ends(morph, tucked, 0.0);
                let turns = (0..points.len())
                    .filter(|&index| {
                        let at = |step: usize| points[(index + step) % points.len()];
                        let (first, second) = (at(1) - at(0), at(2) - at(1));
                        first.x * second.y - first.y * second.x < -1e-6
                    })
                    .count();
                assert!(turns <= 1, "morph {morph} tucked {tucked} bends inward {turns} times");
            }
        }
    }

    #[test]
    fn inset_outline_keeps_the_border_distance() {
        let reach = |inset: f64| ends(0.0, 0.0, inset).iter().map(|point| point.length()).fold(0.0, f64::max);
        assert!((reach(0.0) - reach(1.25) - 1.25).abs() < 0.2);
    }
}
