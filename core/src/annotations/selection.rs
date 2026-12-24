use serde_json::{Map, Value, json};

use super::board::{Context, Surface};
use super::exposure::within;
use super::ink::has;
use super::motion::{Point, distance};
use super::windows::union;
use super::{Area, Unsupported};
use crate::inspection::geometry::Rect;

const COPY_PIXELS: f64 = 2_097_152.0;
const SURFACE_BYTES: u64 = 0x1800_0000;
const PASTE_BYTES: u64 = 16 * 1024 * 1024;
const VERTICES: usize = 2048;
const CLOSED: f64 = 1e-6;
const HANDLES: [Point; 8] =
    [(0.0, 0.0), (1.0, 0.0), (0.0, 1.0), (1.0, 1.0), (0.5, 0.0), (1.0, 0.5), (0.5, 1.0), (0.0, 0.5)];
const HANDLE: f64 = 8.0;
const EDGE: f64 = 4.0;

#[derive(Clone, Debug)]
pub(super) struct Copy {
    pub key: u64,
    pub rect: Rect,
    pub bytes: u64,
    pub outline: Vec<Point>,
}

#[derive(Clone, Debug)]
pub(super) struct Floating {
    pub mark: u64,
    pub pasted: bool,
    pub copy: Copy,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) enum Hold {
    Inside,
    Handle(usize),
}

#[derive(Clone, Debug)]
pub(super) struct Grab {
    hold: Hold,
    from: Point,
    outline: Vec<Point>,
    rect: Option<Rect>,
}

fn frame(points: &[Point]) -> Rect {
    let corner = |point: &Point| Rect::new(point.0, point.1, 0.0, 0.0);
    points.iter().map(corner).reduce(union).unwrap_or_default()
}

pub(super) fn hold(outline: &[Point], point: Point) -> Option<Hold> {
    if outline.is_empty() {
        return None;
    }
    let area = frame(outline);
    let side = area.width.min(area.height);
    let reach = (side * 0.25).min(HANDLE) / 2.0;
    let handle = HANDLES.iter().position(|(across, down)| {
        let (x, y) = (area.x + across * area.width - reach, area.y + down * area.height - reach);
        x <= point.0 && point.0 < x + 2.0 * reach && y <= point.1 && point.1 < y + 2.0 * reach
    });
    let band = (side / 6.0).min(EDGE);
    let (within_width, within_height) =
        ((area.x..=area.max_x()).contains(&point.0), (area.y..=area.max_y()).contains(&point.1));
    let edges = [
        (4, within_width && (point.1 - area.y).abs() <= band),
        (6, within_width && (point.1 - area.max_y()).abs() <= band),
        (7, within_height && (point.0 - area.x).abs() <= band),
        (5, within_height && (point.0 - area.max_x()).abs() <= band),
    ];
    let edge = || edges.iter().find(|(_, near)| *near).map(|(handle, _)| *handle);
    match handle.or_else(edge) {
        Some(handle) => Some(Hold::Handle(handle)),
        None => within(outline, point).then_some(Hold::Inside),
    }
}

fn moved(area: Rect, (x, y): Point, bounds: (f64, f64)) -> Rect {
    let kept = |place: f64, side: f64, limit: f64| place.max(0.0).min((limit - side).max(0.0));
    Rect::new(kept(x, area.width, bounds.0), kept(y, area.height, bounds.1), area.width, area.height)
}

pub(super) fn dragged(hold: Hold, area: Rect, (dx, dy): Point, bounds: (f64, f64)) -> Rect {
    let handle = match hold {
        Hold::Inside => return moved(area, (area.x + dx, area.y + dy), bounds),
        Hold::Handle(handle) => handle,
    };
    let near = |start: f64, end: f64, by: f64| (start + by).max(0.0).min(end - 1.0);
    let far = |start: f64, side: f64, by: f64, limit: f64| (side + by).max(1.0).min(limit - start);
    match handle {
        4 => {
            let y = near(area.y, area.max_y(), dy);
            Rect::new(area.x, y, area.width, area.max_y() - y)
        }
        5 => Rect::new(area.x, area.y, far(area.x, area.width, dx, bounds.0), area.height),
        6 => Rect::new(area.x, area.y, area.width, far(area.y, area.height, dy, bounds.1)),
        7 => {
            let x = near(area.x, area.max_x(), dx);
            Rect::new(x, area.y, area.max_x() - x, area.height)
        }
        _ => {
            let (left, top) = (handle % 2 == 0, handle < 2);
            let (x, wide, room) =
                if left { (area.max_x(), -dx, area.max_x()) } else { (area.x, dx, bounds.0 - area.x) };
            let (y, high, space) =
                if top { (area.max_y(), -dy, area.max_y()) } else { (area.y, dy, bounds.1 - area.y) };
            let (width, height) = (area.width, area.height);
            let along = (wide * width + high * height) / (width * width + height * height);
            let least = (1.0 / width).max(1.0 / height).max(along + 1.0);
            let scale = least.min((room / width).min(space / height));
            let (width, height) = (width * scale, height * scale);
            Rect::new(if left { x - width } else { x }, if top { y - height } else { y }, width, height)
        }
    }
}

fn placed(from: Rect, to: Rect) -> impl Fn(Point) -> Point {
    let (across, down) = (to.width / from.width, to.height / from.height);
    move |(x, y)| (to.x + (x - from.x) * across, to.y + (y - from.y) * down)
}

fn carried(rect: Rect, by: impl Fn(Point) -> Point) -> Rect {
    let ((left, top), (right, bottom)) = (by((rect.x, rect.y)), by((rect.max_x(), rect.max_y())));
    Rect::new(left, top, right - left, bottom - top)
}

fn ready(outline: &[Point]) -> bool {
    let area = frame(outline);
    outline.len() >= 4
        && distance(outline[0], outline[outline.len() - 1]) <= CLOSED
        && area.width >= 1.0
        && area.height >= 1.0
}

fn snapped(outline: &[Point]) -> Rect {
    let area = frame(outline);
    let (x, y) = (area.x.floor(), area.y.floor());
    Rect::new(x, y, area.max_x().ceil() - x, area.max_y().ceil() - y)
}

fn bytes(rect: Rect) -> u64 {
    (rect.width * rect.height * 4.0) as u64
}

impl Surface {
    fn outline(&mut self, points: Vec<Point>, cx: &mut Context) {
        self.outlined = true;
        self.selection = points;
        let points: Vec<Value> = self.selection.iter().map(|(x, y)| json!([x, y])).collect();
        cx.out.effects.push(json!({"op": "selection", "surface": cx.target, "points": points}));
    }

    pub fn deselect(&mut self, cx: &mut Context) {
        (self.floating, self.grab) = (None, None);
        if !self.selection.is_empty() {
            self.outline(Vec::new(), cx);
        }
    }

    fn lifted(&self) -> Option<&Floating> {
        self.floating.as_ref().filter(|floating| self.marks.iter().any(|mark| mark.key == floating.mark))
    }

    fn capture(&mut self, cx: &mut Context) -> Result<Copy, Unsupported> {
        if let Some(floating) = self.lifted() {
            return Ok(Copy { outline: self.selection.clone(), ..floating.copy.clone() });
        }
        let rect = snapped(&self.selection);
        if rect.width * rect.height > COPY_PIXELS {
            return Err(Unsupported);
        }
        *cx.serial += 1;
        let clip: Vec<Value> = self.selection.iter().map(|(x, y)| json!([x, y])).collect();
        let keep = self.copy.as_ref().map(|copy| copy.key);
        cx.out.effects.push(json!({"op": "copy", "surface": cx.target, "copy": *cx.serial, "clip": clip, "keep": keep,
                                   "rect": [rect.x, rect.y, rect.width, rect.height]}));
        Ok(Copy { key: *cx.serial, rect, bytes: bytes(rect), outline: self.selection.clone() })
    }

    fn vacate(&mut self, cx: &mut Context) {
        if let Some(mark) = self.lifted().map(|floating| floating.mark) {
            let removed = self.remove(|other| other.key == mark);
            cx.out.effects.push(json!({"op": "draw", "surface": cx.target, "remove": removed}));
            return;
        }
        let mut erase = Map::new();
        erase.insert("shape".into(), json!("polygon"));
        erase.insert("points".into(), json!(self.selection.iter().map(|(x, y)| json!([x, y])).collect::<Vec<_>>()));
        erase.insert("stroke".into(), Value::Null);
        erase.insert("fill".into(), json!([0.0, 0.0, 0.0, 1.0]));
        erase.insert("width".into(), json!(0.0));
        erase.insert("ink".into(), json!(true));
        erase.insert("erases".into(), json!(true));
        self.append(erase, None, 0, cx);
    }

    fn paste(&mut self, copy: Copy, cx: &mut Context) {
        let mut pasted: u64 = self.marks.iter().filter(|mark| mark.pasted).map(|mark| mark.image).sum();
        let evicted = self.remove(|mark| {
            let gone = mark.pasted && pasted + copy.bytes > PASTE_BYTES;
            if gone {
                pasted -= mark.image;
            }
            gone
        });
        if !evicted.is_empty() {
            cx.out.effects.push(json!({"op": "draw", "surface": cx.target, "remove": evicted}));
        }
        self.float(copy, true, cx);
    }

    fn float(&mut self, copy: Copy, pasted: bool, cx: &mut Context) {
        let mut image = Map::new();
        image.insert("shape".into(), json!("image"));
        image.insert("rect".into(), json!([copy.rect.x, copy.rect.y, copy.rect.width, copy.rect.height]));
        image.insert("copy".into(), json!(copy.key));
        image.insert("stroke".into(), Value::Null);
        image.insert("fill".into(), Value::Null);
        image.insert("width".into(), json!(0.0));
        image.insert("ink".into(), json!(true));
        let mark = self.append(image, None, copy.bytes, cx);
        if let Some(added) = self.marks.last_mut() {
            added.pasted = pasted;
        }
        self.outline(copy.outline.clone(), cx);
        self.floating = Some(Floating { mark, pasted, copy });
    }

    fn drag(&mut self, to: Point, cx: &mut Context) -> Result<(), Unsupported> {
        let Some(mut grab) = self.grab.clone() else { return Err(Unsupported) };
        let area = frame(&grab.outline);
        let target = dragged(grab.hold, area, (to.0 - grab.from.0, to.1 - grab.from.1), self.extent);
        if grab.rect.is_some() || target != area {
            let pasted = self.lifted().map(|floating| floating.pasted);
            let held: u64 = self.marks.iter().map(|mark| mark.image).sum();
            if pasted.is_none() && held + bytes(snapped(&self.selection)) > SURFACE_BYTES {
                return Err(Unsupported);
            }
            let copy = self.capture(cx)?;
            let rect = *grab.rect.get_or_insert(copy.rect);
            self.vacate(cx);
            let place = placed(area, target);
            let outline = grab.outline.iter().map(|point| place(*point)).collect();
            self.float(Copy { rect: carried(rect, place), outline, ..copy }, pasted.unwrap_or(false), cx);
        }
        self.grab = Some(grab);
        Ok(())
    }

    fn lasso(&mut self, vertices: Vec<Point>, held: bool, holding: bool, cx: &mut Context) -> Result<(), Unsupported> {
        let mut outline = if held { self.selection.clone() } else { Vec::new() };
        let (width, height) = self.extent;
        outline.extend(vertices.into_iter().map(|(x, y)| (x.clamp(0.0, width), y.clamp(0.0, height))));
        if outline.len() > VERTICES || !(holding || ready(&outline)) {
            return Err(Unsupported);
        }
        if !held {
            self.floating = None;
        }
        self.outline(outline, cx);
        Ok(())
    }
}

pub(super) fn apply(
    fields: &Map<String, Value>,
    gesture: &str,
    points: &[&str],
    area: Area,
    surface: &mut Surface,
    cx: &mut Context,
) -> Result<(), Unsupported> {
    if ["color", "size", "speed"].iter().any(|key| has(fields, key))
        || !area.valid()
        || surface.tools.iter().any(|(name, pen)| name != "selection" && pen.held)
    {
        return Err(Unsupported);
    }
    surface.extent = (area.bounds_width, area.bounds_height);
    let mut pen = surface.tools.get("selection").cloned().unwrap_or_default();
    let vertices = points
        .iter()
        .map(|point| pen.step(point, &area, false).map(|vertex| area.map(vertex)))
        .collect::<Result<Vec<_>, _>>()?;
    let held = pen.held;
    match gesture {
        "stroke" | "hold" | "lift" => {
            let able = if gesture == "lift" { held && vertices.len() <= 1 } else { !vertices.is_empty() };
            if !able {
                return Err(Unsupported);
            }
            pen.held = gesture == "hold";
            if !held {
                let outline = surface.selection.clone();
                surface.grab =
                    hold(&outline, vertices[0]).map(|hold| Grab { hold, from: vertices[0], outline, rect: None });
            }
            if surface.grab.is_some() {
                if let Some(to) = vertices.last() {
                    surface.drag(*to, cx)?;
                }
                if !pen.held {
                    surface.grab = None;
                }
            } else {
                surface.lasso(vertices, held, pen.held, cx)?;
            }
        }
        "copy" | "cut" => {
            if held || !vertices.is_empty() || surface.selection.is_empty() {
                return Err(Unsupported);
            }
            surface.copy = Some(surface.capture(cx)?);
            if gesture == "cut" {
                surface.vacate(cx);
                surface.deselect(cx);
            }
        }
        "paste" => {
            let Some(copy) = surface.copy.clone().filter(|_| !held && vertices.len() <= 1) else {
                return Err(Unsupported);
            };
            let from = frame(&copy.outline);
            let to = vertices.first().map_or(from, |point| moved(from, *point, surface.extent));
            let place = placed(from, to);
            let outline = copy.outline.iter().map(|point| place(*point)).collect();
            surface.floating = None;
            surface.paste(Copy { rect: carried(copy.rect, place), outline, ..copy }, cx);
        }
        _ => return Err(Unsupported),
    }
    surface.tools.insert("selection".into(), pen);
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    const BOX: [Point; 5] = [(100.0, 100.0), (180.0, 100.0), (180.0, 160.0), (100.0, 160.0), (100.0, 100.0)];
    const SCREEN: (f64, f64) = (400.0, 300.0);

    #[test]
    fn handles_win_over_edges_and_edges_over_the_inside() {
        let found = |x: f64, y: f64| hold(&BOX, (x, y));
        for (index, (across, down)) in HANDLES.iter().enumerate() {
            assert_eq!(found(100.0 + across * 80.0, 100.0 + down * 60.0), Some(Hold::Handle(index)));
        }
        assert_eq!([found(96.0, 96.0), found(95.9, 100.0)], [Some(Hold::Handle(0)), None]);
        assert_eq!([found(120.0, 104.0), found(120.0, 96.0)], [Some(Hold::Handle(4)), Some(Hold::Handle(4))]);
        assert_eq!([found(120.0, 104.1), found(120.0, 95.9)], [Some(Hold::Inside), None]);
        assert_eq!([found(176.0, 115.0), found(104.0, 145.0)], [Some(Hold::Handle(5)), Some(Hold::Handle(7))]);
        assert_eq!(found(120.0, 157.0), Some(Hold::Handle(6)));
    }

    #[test]
    fn the_outline_marches_one_period_in_half_a_second() {
        let ants = crate::annotations::ANTS;
        assert_eq!([ants.width, ants.dash, ants.shift, ants.seconds], [1.0, 4.0, -8.0, 0.5]);
    }

    #[test]
    fn a_corner_keeps_the_proportions_and_the_screen() {
        let area = Rect::new(100.0, 100.0, 80.0, 60.0);
        let drag = |handle, dx, dy| dragged(Hold::Handle(handle), area, (dx, dy), SCREEN);
        assert_eq!(drag(3, 80.0, 60.0), Rect::new(100.0, 100.0, 160.0, 120.0));
        assert_eq!(drag(0, -40.0, -30.0), Rect::new(60.0, 70.0, 120.0, 90.0));
        let most = drag(3, 9000.0, 9000.0);
        assert!((most.max_y() - 300.0).abs() < 1e-9 && (most.width - 800.0 / 3.0).abs() < 1e-9);
        let least = drag(3, -900.0, -900.0);
        assert!((least.height - 1.0).abs() < 1e-9 && (least.width - 4.0 / 3.0).abs() < 1e-9);
        assert_eq!(drag(4, 0.0, 900.0), Rect::new(100.0, 159.0, 80.0, 1.0));
        assert_eq!(drag(7, -900.0, 0.0), Rect::new(0.0, 100.0, 180.0, 60.0));
        assert_eq!(drag(5, 900.0, 5.0), Rect::new(100.0, 100.0, 300.0, 60.0));
        assert_eq!(drag(6, 5.0, -900.0), Rect::new(100.0, 100.0, 80.0, 1.0));
        assert_eq!(dragged(Hold::Inside, area, (-900.0, 900.0), SCREEN), Rect::new(0.0, 240.0, 80.0, 60.0));
    }
}
