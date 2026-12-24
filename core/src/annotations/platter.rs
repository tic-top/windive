use std::iter::once;

use super::windows::union;
use crate::inspection::geometry::Rect;
use crate::motion::ease_smoothstep;

pub type Rgba = [f64; 4];
pub type Point = (f64, f64);

const CORNER: f64 = 0.45;
const DOT: f64 = 0.425;
const GAP: f64 = 0.12;
const SLACK: f64 = 0.25;
const ROOM: f64 = 0.6;
const LEADING: f64 = 0.1;
const COVER: f64 = 2.7;
const SHADOW_REACH: f64 = 3.2;

pub fn dot_radius(size: f64) -> f64 {
    size * DOT
}

pub fn padding(size: f64) -> f64 {
    size * CORNER
}

pub fn shadow_margin(size: f64) -> f64 {
    (padding(size) * SHADOW_REACH).ceil()
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Shadow {
    pub offset: f64,
    pub blur: f64,
    pub opacity: f64,
    pub margin: f64,
}

pub fn shadow(size: f64) -> Shadow {
    let unit = padding(size);
    Shadow { offset: unit * 0.2, blur: unit * 1.5, opacity: 0.0915, margin: shadow_margin(size) }
}

pub fn lerp(from: f64, to: f64, p: f64) -> f64 {
    from + (to - from) * p
}

pub fn lerp_rect(from: Rect, to: Rect, p: f64) -> Rect {
    Rect::new(
        lerp(from.x, to.x, p),
        lerp(from.y, to.y, p),
        lerp(from.width, to.width, p),
        lerp(from.height, to.height, p),
    )
}

pub fn mirrored_rect(rect: Rect, width: f64, rtl: bool) -> Rect {
    if rtl { Rect { x: width - rect.max_x(), ..rect } } else { rect }
}

pub fn mirrored(point: Point, width: f64, rtl: bool) -> Point {
    if rtl { (width - point.0, point.1) } else { point }
}

pub fn corner(body: Rect, size: f64, multiline: bool) -> f64 {
    let half = body.width.min(body.height) * 0.5;
    if multiline { half.min(size) } else { half }
}

pub fn distance(body: Rect, size: f64, multiline: bool, (x, y): Point) -> f64 {
    let ex = (x - (body.x + body.width * 0.5)).abs() - body.width * 0.5;
    let ey = (y - (body.y + body.height * 0.5)).abs() - body.height * 0.5;
    let corner = corner(body, size, multiline);
    let outside = (ex + corner).max(0.0).hypot((ey + corner).max(0.0)) - corner;
    if multiline { outside.max(ex.max(ey)) } else { outside }
}

fn cover_reach() -> f64 {
    (1.0 - 0.2109375f64.cbrt()).sqrt() * 4.0
}

pub fn cover(distance: f64, radius: f64) -> f64 {
    ((distance + radius).max(0.0) / (radius * cover_reach())).min(1.0).powf(COVER)
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Canvas {
    pub width: f64,
    pub height: f64,
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Platter {
    pub body: Rect,
    pub dot: Point,
    pub emerging: bool,
    pub ink: Rgba,
    pub fill: Rgba,
    pub size: f64,
    pub multiline: bool,
    pub rtl: bool,
    pub scale: f64,
}

impl Platter {
    pub fn distance(&self, point: Point) -> f64 {
        distance(self.body, self.size, self.multiline, point)
    }

    pub fn cover(&self, point: Point) -> f64 {
        cover(self.distance(point), dot_radius(self.size))
    }

    fn mirrored(&self, width: f64) -> Platter {
        Platter { body: mirrored_rect(self.body, width, self.rtl), dot: mirrored(self.dot, width, self.rtl), ..*self }
    }

    fn room_beside(&self, canvas: Canvas) -> bool {
        self.body.max_x() + dot_radius(self.size) * 3.0 + self.size * ROOM <= canvas.width
    }

    fn room_below(&self, canvas: Canvas) -> bool {
        self.body.max_y() + dot_radius(self.size) * 3.0 <= canvas.height
    }

    pub fn placed(self, canvas: Canvas) -> Platter {
        let mut platter = self.mirrored(canvas.width);
        let radius = dot_radius(self.size);
        if platter.room_beside(canvas) || platter.room_below(canvas) {
            platter.dot.0 = platter.dot.0.max(radius).min(canvas.width - radius);
            return platter.mirrored(canvas.width);
        }
        platter.tightened(canvas).mirrored(canvas.width)
    }

    fn tightened(mut self, canvas: Canvas) -> Platter {
        let radius = dot_radius(self.size);
        let left = self.dot.0 - radius;
        let edge = canvas.width.min(self.body.max_x()) - self.size * GAP;
        let x = self.dot.0.min((left + edge) * 0.5).max(0.0).min(canvas.width);
        let reach = radius + self.distance((x, self.dot.1));
        let depth = if reach < 0.0 { radius } else { (radius - reach).max(0.0) };
        let room = [canvas.width - x, canvas.height - self.dot.1, x, x - left, depth]
            .into_iter()
            .fold(f64::INFINITY, f64::min);
        self.scale = (room / (radius * self.scale)).clamp(0.0, 1.0);
        self.dot.0 = x;
        self.emerging = false;
        self
    }

    pub fn rest(&self, canvas: Canvas) -> Point {
        if !self.emerging {
            return self.dot;
        }
        let platter = self.mirrored(canvas.width);
        let radius = dot_radius(self.size);
        let clear = radius * 2.0 * self.scale;
        let rest = if platter.room_beside(canvas) {
            (platter.body.max_x() + clear, platter.dot.1)
        } else if platter.room_below(canvas) {
            let right = platter.body.max_x().min(canvas.width) - radius;
            (platter.dot.0.max(platter.body.x + radius).min(right), platter.body.max_y() + clear)
        } else {
            platter.dot
        };
        mirrored(rest, canvas.width, self.rtl)
    }

    pub fn settling(&self, start: Point, canvas: Canvas, p: f64) -> Point {
        let rest = mirrored(self.rest(canvas), canvas.width, self.rtl);
        let start = mirrored(start, canvas.width, self.rtl);
        let body = mirrored_rect(self.body, canvas.width, self.rtl);
        let beside = body.max_x() < rest.0;
        let (travel, room) =
            if beside { (rest.0 - start.0, canvas.width - rest.0) } else { (rest.1 - start.1, canvas.height - rest.1) };
        let radius = dot_radius(self.size) * self.scale;
        let bump = (travel * 0.25).min(radius * 0.32).min(4.0).min(room - radius).max(0.0);
        let t = (p * 2.0).min(1.0);
        let eased = t * t * t * (t * (t * 6.0 - 15.0) + 10.0);
        let arch = p * 4.0 * (1.0 - p);
        let hump = arch * (arch * (arch * bump));
        let (x, y) = (lerp(start.0, rest.0, eased), lerp(start.1, rest.1, eased));
        mirrored(if beside { (x + hump, y) } else { (x, y + hump) }, canvas.width, self.rtl)
    }

    pub fn toward(&self, next: &Platter, p: f64) -> Platter {
        let p = ease_smoothstep(p);
        Platter {
            body: lerp_rect(self.body, next.body, p),
            dot: (lerp(self.dot.0, next.dot.0, p), lerp(self.dot.1, next.dot.1, p)),
            ..*next
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Row {
    pub x: f64,
    pub baseline: f64,
    pub width: f64,
    pub trailing: f64,
    pub rtl: bool,
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Text {
    pub size: f64,
    pub ascent: f64,
    pub descent: f64,
    pub line: f64,
    pub anchor: Point,
    pub canvas: Canvas,
    pub platter: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Layout {
    pub body: Rect,
    pub corner: f64,
    pub x: f64,
    pub y: f64,
    pub multiline: bool,
    pub rtl: bool,
    pub emerging: bool,
    pub widened: bool,
}

impl Text {
    pub fn wrap(&self) -> f64 {
        self.canvas.width - self.anchor.0 - if self.platter { padding(self.size) } else { 0.0 }
    }

    pub fn place(&self, rows: &mut [Row]) -> usize {
        let fitting = rows.iter().take_while(|row| row.baseline + self.descent <= self.canvas.height).count();
        let rows = &mut rows[..fitting];
        let Some(last) = rows.last() else { return 0 };
        let below = self.canvas.height - last.baseline - self.descent;
        let gaps = (rows.len() - 1) as f64;
        let leading = if self.platter && self.line * LEADING * gaps <= below { self.line * LEADING } else { 0.0 };
        let widest = rows.iter().fold(0.0, |widest: f64, row| widest.max(row.width - row.trailing));
        for (index, row) in rows.iter_mut().enumerate() {
            row.x = self.anchor.0 + if row.rtl { widest - (row.width - row.trailing) } else { 0.0 };
            row.baseline += leading * index as f64;
        }
        fitting
    }

    pub fn layout(&self, rows: &[Row]) -> Option<Layout> {
        self.surround(rows.iter().copied())
    }

    fn surround(&self, rows: impl Iterator<Item = Row>) -> Option<Layout> {
        let (mut ink, mut last, mut count): (Option<Rect>, Option<Row>, usize) = (None, None, 0);
        for row in rows {
            let x = if row.rtl { row.x - row.trailing } else { row.x };
            let area = Rect::new(x, row.baseline - self.ascent, row.width, self.ascent + self.descent);
            ink = Some(ink.map_or(area, |ink| union(ink, area)));
            (last, count) = (Some(row), count + 1);
        }
        let last = last?;
        let ink = ink?;
        let pad = if self.platter { padding(self.size) } else { 0.0 };
        let (x, y) = ((ink.x - pad).floor(), (ink.y - pad).floor());
        let body = Rect::new(x, y, (ink.max_x() + pad).ceil() - x, (ink.max_y() + pad).ceil() - y);
        let middle = body.x + body.width * 0.5;
        let slack = self.size * SLACK;
        let left = body.x.min(slack).max(0.0);
        let right = (self.canvas.width - body.max_x()).min(slack).max(0.0);
        let mut body = Rect { x: body.x - left, width: body.width + left + right, ..body };
        let multiline = count > 1;
        let widened = !multiline && body.width < body.height;
        if widened {
            let width = body.height.min(self.canvas.width);
            let x = (middle - width * 0.5).max(0.0).min(self.canvas.width - width);
            body = Rect { x, width, ..body };
        }
        let reach = dot_radius(self.size) + self.size * GAP;
        let x = if last.rtl { last.x - last.trailing - reach } else { last.x + last.width + reach };
        let y = last.baseline - (self.ascent - self.descent) * 0.5;
        let emerging = distance(body, self.size, multiline, (x, y)) + dot_radius(self.size) > 0.0;
        let corner = corner(body, self.size, multiline);
        Some(Layout { body, corner, x, y, multiline, rtl: last.rtl, emerging, widened })
    }

    pub fn writing(&self, rows: &[Row], row: usize, written: f64, previous: f64) -> Option<Layout> {
        let full = self.layout(rows)?;
        let current = rows.get(row)?;
        let missing = (current.width - written).max(0.0);
        let trailing = (current.trailing - missing).max(0.0);
        let x = if current.rtl { current.x + (missing - (current.trailing - trailing)) } else { current.x };
        let part = Row { x, width: written, trailing, ..*current };
        if row + 1 == rows.len() && missing <= 0.0 {
            return Some(full);
        }
        let mut layout = self.surround(rows[..row].iter().copied().chain(once(part)))?;
        if !self.platter {
            return Some(layout);
        }
        let (width, rtl) = (self.canvas.width, layout.rtl);
        let (radius, pad) = (dot_radius(self.size), padding(self.size));
        let (mut body, whole) = (mirrored_rect(layout.body, width, rtl), mirrored_rect(full.body, width, rtl));
        let mut dot = mirrored((layout.x, layout.y), width, rtl);
        let inner = radius + pad * SLACK;
        let mut below = false;
        if whole.max_x() < dot.0 + inner
            && let Some(next) = rows.get(row + 1)
        {
            let drop = next.baseline - current.baseline;
            if next.rtl == rtl && dot.1 + drop + radius <= self.canvas.height {
                let start = if rtl { width - next.x - next.width + next.trailing } else { next.x };
                dot = (start + radius + self.size * GAP, dot.1 + drop);
                body.height = (body.height + drop).min(whole.max_y() - body.y);
                body.width = whole.width;
                below = true;
                layout.multiline = true;
            }
        }
        let needed = dot.0 + radius + pad - body.x;
        body.width = previous.max(needed).min(whole.width).max(body.width);
        let platter = Platter { body, size: self.size, ..Platter::default() };
        let ending = !below && !full.widened && row + 1 == rows.len() && whole.width <= body.width;
        if ending || dot.0 + radius > width {
            let whole = Platter { body: whole, ..platter };
            if !whole.room_beside(self.canvas) && whole.room_below(self.canvas) {
                let edge = width.min(body.max_x()) - radius - pad;
                let end = mirrored((full.x, full.y), width, rtl).0.min(width - radius);
                let slide = ((dot.0 - edge) / (end - edge).max(1.0)).clamp(0.0, 1.0);
                dot.0 = dot.0.min(body.max_x() - inner).min(width - radius);
                dot.1 += slide * ((body.max_y() + radius * 0.5).min(self.canvas.height - radius) - dot.1);
            }
        } else if platter.room_beside(self.canvas) || platter.room_below(self.canvas) {
            dot.0 = dot.0.max(body.x + inner).min(body.max_x() - inner).min(width - radius);
        }
        layout.emerging = ending || body.max_y() < dot.1 + radius;
        layout.body = mirrored_rect(body, width, rtl);
        layout.corner = corner(body, self.size, layout.multiline);
        (layout.x, layout.y) = mirrored(dot, width, rtl);
        Some(layout)
    }

    pub fn bare(&self, layout: &Layout) -> Point {
        let (radius, canvas) = (dot_radius(self.size), self.canvas);
        if (radius..=canvas.width - radius).contains(&layout.x) {
            return (layout.x, layout.y);
        }
        let below = layout.body.max_y() + radius + self.size * GAP;
        if below + radius <= canvas.height {
            return (layout.x.max(radius).min(canvas.width - radius), below);
        }
        let inset = ((radius + layout.x.min(canvas.width - layout.x)) * 0.5).max(0.0);
        (layout.x.max(inset).min(canvas.width - inset), layout.y)
    }

    pub fn arrival(&self, rtl: bool) -> Point {
        let (width, height) = (self.canvas.width, self.canvas.height);
        let (x, y) = mirrored(self.anchor, width, rtl);
        let radius = dot_radius(self.size);
        if !self.platter {
            let side = radius * 2.0;
            let x = (if rtl { width - x - side } else { x }).min(width - side).max(0.0);
            return (x + radius, y.min(height - side).max(0.0) + radius);
        }
        let radius = radius * 1.63;
        let x = x - padding(self.size) - self.size * SLACK + radius;
        let y = y + (self.ascent - self.descent) * 0.5;
        mirrored((x.min(width - radius).max(radius), y.min(height - radius).max(radius)), width, rtl)
    }
}

pub struct Bridge {
    pub body: Rect,
    pub size: f64,
    pub multiline: bool,
    pub dot: Point,
}

impl Bridge {
    pub fn strength(&self) -> Option<f64> {
        let radius = dot_radius(self.size);
        let reach = radius + distance(self.body, self.size, self.multiline, self.dot);
        (reach > 0.0)
            .then(|| if reach >= radius * 3.0 { 0.0 } else { ease_smoothstep((reach / (radius * 0.65)).min(1.0)) })
    }

    pub fn inside(&self, strength: f64, point: Point) -> bool {
        let away = distance(self.body, self.size, self.multiline, point);
        if away <= 0.0 {
            return false;
        }
        let radius = dot_radius(self.size);
        let reach = 1.0 / (radius * 2.0).powi(2);
        let falloff = |squared: f64| (1.0 - squared * reach).max(0.0).powi(3);
        let ball = falloff((point.0 - self.dot.0).powi(2) + (point.1 - self.dot.1).powi(2));
        if strength <= 0.0 {
            return ball >= 0.421875;
        }
        let edge = falloff((radius + away).max(0.0).powi(2));
        ball.max(edge) + strength * ball.min(edge) >= 0.421875
    }

    pub fn coverage(&self, strength: f64, (x, y): Point, pixel: f64) -> f64 {
        const SAMPLES: u32 = 4;
        let hits = (0..SAMPLES * SAMPLES)
            .filter(|sample| {
                let offset = |index: u32| (f64::from(index) + 0.5) / f64::from(SAMPLES) * pixel;
                self.inside(strength, (x + offset(sample % SAMPLES), y + offset(sample / SAMPLES)))
            })
            .count();
        hits as f64 / f64::from(SAMPLES * SAMPLES)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const CANVAS: Canvas = Canvas { width: 400.0, height: 300.0 };

    fn text(platter: bool) -> Text {
        Text { size: 20.0, ascent: 19.0, descent: 5.0, line: 21.6, anchor: (100.0, 50.0), canvas: CANVAS, platter }
    }

    fn row(width: f64, trailing: f64, rtl: bool) -> Row {
        Row { x: 0.0, baseline: 69.0, width, trailing, rtl }
    }

    #[test]
    fn a_dot_covering_the_body_edge_is_hidden_and_a_clear_one_is_whole() {
        assert_eq!(cover(-20.0, 8.5), 0.0);
        assert_eq!(cover(30.0, 8.5), 1.0);
        assert!((cover(0.0, 8.5) - 0.080311).abs() < 1e-5);
    }

    #[test]
    fn a_single_letter_becomes_a_circle() {
        let mut rows = [row(5.0, 0.0, false)];
        text(true).place(&mut rows);
        let layout = text(true).layout(&rows).unwrap();
        assert!(layout.widened);
        assert_eq!(layout.body.width, layout.body.height);
        assert_eq!(layout.corner, layout.body.width / 2.0);
    }

    #[test]
    fn right_to_left_rows_share_the_right_edge() {
        let mut rows = [row(100.0, 5.0, true), Row { baseline: 90.6, ..row(40.0, 0.0, true) }];
        text(true).place(&mut rows);
        assert_eq!(rows[0].x, 100.0);
        assert_eq!(rows[1].x, 155.0);
        let layout = text(true).layout(&rows).unwrap();
        assert!(layout.rtl && layout.x < 155.0);
    }

    #[test]
    fn the_body_never_shrinks_while_a_row_is_written() {
        let text = text(true);
        let mut rows = [row(200.0, 0.0, false)];
        text.place(&mut rows);
        let mut width = 0.0;
        for step in 0..=20 {
            let layout = text.writing(&rows, 0, f64::from(step) * 10.0, width).unwrap();
            assert!(layout.body.width >= width, "step {step}");
            width = layout.body.width;
        }
        assert_eq!(width, text.layout(&rows).unwrap().body.width);
    }

    #[test]
    fn a_dot_without_room_shrinks_inside_the_body() {
        let canvas = Canvas { width: 120.0, height: 60.0 };
        let body = Rect::new(5.0, 10.0, 112.0, 40.0);
        let platter =
            Platter { body, dot: (110.0, 30.0), emerging: true, size: 20.0, scale: 1.0, ..Platter::default() };
        let placed = platter.placed(canvas);
        assert!(!placed.emerging && placed.scale < 1.0);
        assert_eq!(placed.rest(canvas), placed.dot);
    }

    #[test]
    fn the_settling_dot_ends_clear_of_the_body() {
        let body = Rect::new(80.0, 40.0, 100.0, 40.0);
        let platter =
            Platter { body, dot: (182.0, 60.0), emerging: true, size: 20.0, scale: 1.0, ..Platter::default() };
        assert_eq!(platter.settling((160.0, 60.0), CANVAS, 0.0), (160.0, 60.0));
        assert_eq!(platter.settling((160.0, 60.0), CANVAS, 1.0), (197.0, 60.0));
    }

    #[test]
    fn the_bridge_joins_a_near_dot_and_leaves_a_far_one_round() {
        let body = Rect::new(80.0, 40.0, 100.0, 40.0);
        let near = Bridge { body, size: 20.0, multiline: false, dot: (186.0, 60.0) };
        let far = Bridge { dot: (230.0, 60.0), ..near };
        let between = |bridge: &Bridge| bridge.inside(bridge.strength().unwrap(), (181.0, 60.0));
        assert!(between(&near) && !between(&far));
        assert!(!near.inside(near.strength().unwrap(), (130.0, 60.0)));
        for strength in [0.0, 1.0] {
            assert!(far.inside(strength, (230.0 + 8.49, 60.0)) && !far.inside(strength, (230.0 + 8.51, 60.0)));
        }
    }
}
