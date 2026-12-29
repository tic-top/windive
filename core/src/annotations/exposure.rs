use super::board::Mark;
use super::layers::Reach;
use super::motion::{Point, distance};
use super::windows::{encloses, grown};
use crate::inspection::geometry::Rect;

const SPACING: f64 = 2.0;
const STEPS: f64 = 64.0;

fn contains(rect: Rect, (x, y): Point) -> bool {
    rect.x <= x && x < rect.max_x() && rect.y <= y && y < rect.max_y()
}

fn nearest(points: &[Point], from: Point) -> Point {
    let on = |start: Point, end: Point| {
        let (dx, dy) = (end.0 - start.0, end.1 - start.1);
        let along = ((from.0 - start.0) * dx + (from.1 - start.1) * dy) / (dx * dx + dy * dy).max(f64::MIN_POSITIVE);
        let along = along.clamp(0.0, 1.0);
        (start.0 + dx * along, start.1 + dy * along)
    };
    let closest = |best: Point, next: Point| if distance(from, next) < distance(from, best) { next } else { best };
    points.windows(2).map(|pair| on(pair[0], pair[1])).fold(points[0], closest)
}

pub(super) fn within(polygon: &[Point], (x, y): Point) -> bool {
    let mut inside = false;
    for (index, end) in polygon.iter().enumerate() {
        let start = polygon[(index + polygon.len() - 1) % polygon.len()];
        if (start.1 > y) != (end.1 > y) {
            inside ^= x < start.0 + (end.0 - start.0) * (y - start.1) / (end.1 - start.1);
        }
    }
    inside
}

fn samples(mark: &Mark, mut visit: impl FnMut(Point, f64) -> bool) -> bool {
    if let Reach::Along(points) = &mark.reach {
        let half = mark.width / 2.0;
        let between = |pair: &[Point]| {
            let count = (distance(pair[0], pair[1]) / SPACING).ceil().clamp(1.0, 4096.0);
            let at = |step: f64| pair[0].0 + (pair[1].0 - pair[0].0) * step / count;
            let across = |step: f64| pair[0].1 + (pair[1].1 - pair[0].1) * step / count;
            (0..=count as u32).map(|step| (at(f64::from(step)), across(f64::from(step)))).collect::<Vec<_>>()
        };
        return points.windows(2).flat_map(between).any(|point| visit(point, half));
    }
    let Some(area) = mark.bounds() else { return false };
    let step = |side: f64| SPACING.max(side / STEPS);
    let (across, down) = (step(area.width), step(area.height));
    (0..=(area.height / down) as u32).any(|row| {
        (0..=(area.width / across) as u32)
            .any(|column| visit((area.x + f64::from(column) * across, area.y + f64::from(row) * down), 0.0))
    })
}

fn contact(eraser: &Mark, point: Point, half: f64) -> Option<Point> {
    let polygon = eraser.value.get("shape").is_some_and(|shape| shape == "polygon");
    let radius = eraser.width / 2.0;
    match &eraser.reach {
        Reach::Along(points) if polygon => within(points, point).then_some(point),
        Reach::Along(points) => {
            let center = nearest(points, point);
            let apart = distance(point, center);
            let part = half / (half + radius).max(f64::MIN_POSITIVE);
            (apart <= half + radius)
                .then_some((point.0 + (center.0 - point.0) * part, point.1 + (center.1 - point.1) * part))
        }
        Reach::Around(rect) => encloses(grown(*rect, half), Rect::new(point.0, point.1, 0.0, 0.0)).then_some(point),
        _ => None,
    }
}

pub(super) fn touches(eraser: &Mark, mark: &Mark, by: Point, covers: &[Rect]) -> bool {
    samples(mark, |(x, y), half| {
        contact(eraser, (x + by.0, y + by.1), half)
            .is_some_and(|(x, y)| !covers.iter().any(|cover| contains(*cover, (x + eraser.offset.0, y + eraser.offset.1))))
    })
}
