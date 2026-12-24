use crate::composer_placement::ComposerRect;

const CORNER_ON_DIAGONAL: f64 = 1.0 - std::f64::consts::FRAC_1_SQRT_2;
const CLOSE_REACH: f64 = 13.0;
const HOVER_KEPT: f64 = 20.001;
const PRESS_REACH: f64 = 3.0;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct GlassPoint {
    pub x: f64,
    pub y: f64,
}

#[derive(Clone, Copy, Debug)]
pub struct Contour<'a> {
    pub points: &'a [GlassPoint],
    pub width: f64,
    pub height: f64,
}

#[derive(Clone, Copy, Debug)]
pub struct Region<'a> {
    pub frame: ComposerRect,
    pub radius: f64,
    pub contour: Option<Contour<'a>>,
    pub drags: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct GlassHit {
    pub region: i32,
    pub drags: bool,
    pub close: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct PanelPress {
    pub pressed: bool,
    pub drags: bool,
}

fn corner(frame: ComposerRect, radius: f64) -> f64 {
    radius.min(frame.width.min(frame.height) * 0.5).max(0.0)
}

fn rounded_distance(frame: ComposerRect, radius: f64, x: f64, y: f64) -> f64 {
    let radius = corner(frame, radius);
    let beyond = |at: f64, start: f64, length: f64| (at - start - length * 0.5).abs() - length * 0.5 + radius;
    let (dx, dy) = (beyond(x, frame.x, frame.width), beyond(y, frame.y, frame.height));
    dx.max(0.0).hypot(dy.max(0.0)) + dx.max(dy).min(0.0) - radius
}

fn contour_distance(contour: Contour, frame: ComposerRect, x: f64, y: f64) -> f64 {
    let scale = |length: f64, size: f64| if size > 0.0 { length / size } else { 1.0 };
    let (across, down) = (scale(frame.width, contour.width), scale(frame.height, contour.height));
    let place = |point: GlassPoint| (frame.x + point.x * across - x, frame.y + point.y * down - y);
    let mut nearest = f64::INFINITY;
    let mut winding = 0;
    let Some(last) = contour.points.last() else { return nearest };
    let mut from = place(*last);
    for point in contour.points {
        let to = place(*point);
        let (dx, dy) = (to.0 - from.0, to.1 - from.1);
        let length = dx * dx + dy * dy;
        let along = if length > 0.0 { (-(from.0 * dx + from.1 * dy) / length).clamp(0.0, 1.0) } else { 0.0 };
        nearest = nearest.min((from.0 + dx * along).hypot(from.1 + dy * along));
        let side = from.0 * dy - from.1 * dx;
        if from.1 <= 0.0 && to.1 > 0.0 && side > 0.0 {
            winding += 1;
        } else if from.1 > 0.0 && to.1 <= 0.0 && side < 0.0 {
            winding -= 1;
        }
        from = to;
    }
    if winding != 0 { -nearest } else { nearest }
}

fn distance(region: &Region, x: f64, y: f64) -> f64 {
    match region.contour {
        Some(contour) => contour_distance(contour, region.frame, x, y),
        None => rounded_distance(region.frame, region.radius, x, y),
    }
}

fn on_close(header: &Region, x: f64, y: f64) -> bool {
    let inset = corner(header.frame, header.radius) * CORNER_ON_DIAGONAL;
    let within = |at: f64, center: f64| at >= center - CLOSE_REACH && at < center + CLOSE_REACH;
    within(x, header.frame.x + inset) && within(y, header.frame.y + inset)
}

pub fn hit<'a>(regions: impl DoubleEndedIterator<Item = Region<'a>> + ExactSizeIterator + Clone, x: f64, y: f64, shows_close: bool) -> GlassHit {
    let close = shows_close && regions.clone().next().is_some_and(|header| on_close(&header, x, y));
    regions
        .enumerate()
        .rev()
        .find(|(_, region)| distance(region, x, y) < 0.0)
        .map_or(GlassHit { region: -1, drags: false, close }, |(index, region)| GlassHit {
            region: index as i32,
            drags: region.drags,
            close,
        })
}

pub fn hovers(header: &Region, x: f64, y: f64, shown: bool) -> bool {
    distance(header, x, y) <= if shown { HOVER_KEPT } else { 0.0 }
}

pub fn press(dx: f64, dy: f64, compact: bool) -> PanelPress {
    let distance = if compact { dx.abs() } else { dx.hypot(dy) };
    PanelPress { pressed: distance < PRESS_REACH, drags: dx.abs() >= PRESS_REACH }
}
