use super::flight::{Flight, Origin};
use super::platter::{Bridge, Layout, Platter, Rgba, Text, corner, cover, dot_radius, lerp, shadow_margin};
use super::windows::union;
use crate::composer_motion::{ease_in_out, ease_out};
use crate::inspection::geometry::Rect;
use crate::motion::ease_smoothstep;

const FADE: f64 = 0.15;
const LINGER: f64 = 1.0;
const SETTLE: f64 = 0.68;
const STEP: f64 = 0.05;
const HASTE: f64 = 1.22;
const HOP: f64 = 1.4;
const BLOOM: f64 = 1.63;
const SEED: f64 = 0.72;
const HOLD: f64 = 0.68;
const BLUR_IN: f64 = 6.0;
const BLUR_OUT: f64 = 3.0;

pub fn bloom(w: f64) -> f64 {
    let turn = std::f64::consts::PI * w;
    (1.0 - (-2.2 * w).exp() * (turn.cos() + 0.7002817496043395 * turn.sin())) / 1.110803158362334
}

fn blend(from: Rgba, to: Rgba, p: f64) -> Rgba {
    std::array::from_fn(|channel| lerp(from[channel], to[channel], p))
}

fn progress(now: f64, start: f64, span: f64) -> f64 {
    if span > 0.0 { ((now - start) / span).clamp(0.0, 1.0) } else { 1.0 }
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Note {
    pub key: u64,
    pub text: Text,
    pub layout: Layout,
    pub whole: Rect,
    pub ink: Rgba,
    pub fill: Rgba,
}

impl Note {
    fn platter(&self) -> Platter {
        let Layout { body, x, y, multiline, rtl, emerging, .. } = self.layout;
        let dot = if self.text.platter { (x, y) } else { self.text.bare(&self.layout) };
        Platter {
            body,
            dot,
            emerging,
            ink: self.ink,
            fill: self.fill,
            size: self.text.size,
            multiline,
            rtl,
            scale: 1.0,
        }
    }

    fn writing(&self) -> Platter {
        let mut platter = self.platter();
        if self.text.platter {
            let inset = dot_radius(platter.size) * 1.04;
            let (left, right) = (platter.body.x + inset, platter.body.max_x() - inset);
            platter.dot.0 = platter.dot.0.min(right).max(left);
            if platter.emerging {
                platter.dot.1 = platter.body.y + platter.body.height * 0.5;
            }
            platter.emerging = false;
        }
        platter
    }

    fn resting(&self) -> Platter {
        if self.text.platter { self.platter().placed(self.text.canvas) } else { self.platter() }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Sprite {
    pub mark: u64,
    pub extent: Rect,
    pub body: Rect,
    pub corner: f64,
    pub multiline: bool,
    pub platter: bool,
    pub flying: bool,
    pub bridged: bool,
    pub fill: Rgba,
    pub ink: Rgba,
    pub size: f64,
    pub x: f64,
    pub y: f64,
    pub radius: f64,
    pub opacity: f64,
    pub softness: f64,
    pub reveal: f64,
    pub feather: f64,
    pub strength: f64,
    pub reach: f64,
}

#[derive(Clone, Debug)]
struct Travel {
    start: f64,
    span: f64,
    origin: Option<Origin>,
    course: Option<(Flight, f64)>,
}

#[derive(Clone, Copy, Debug)]
struct Move {
    from: Platter,
    start: f64,
    span: f64,
}

#[derive(Clone, Debug, Default)]
pub struct Cursor {
    pub key: Option<u64>,
    platter: bool,
    shown: Option<f64>,
    travel: Option<Travel>,
    note: Option<Note>,
    step: Option<Move>,
    pub pause: f64,
    pub lifted: Option<f64>,
    settled: Option<Platter>,
    extent: Option<Rect>,
}

impl Cursor {
    pub fn busy(&self, now: f64) -> bool {
        self.key.is_some() && self.lifted.is_none_or(|lifted| now < lifted)
    }

    fn end(&self) -> Option<f64> {
        let emerging = self.settled.map_or(self.platter, |platter| self.platter && platter.emerging);
        self.lifted.map(|lifted| lifted + if emerging { SETTLE } else { 0.0 } + LINGER)
    }

    pub fn alive(&self, now: f64) -> bool {
        self.key.is_some() && self.end().is_none_or(|end| now < end + FADE)
    }

    fn origin(&self, now: f64) -> Option<Origin> {
        if self.busy(now) || self.end().is_none_or(|end| now >= end) {
            return None;
        }
        let look = self.look(now)?;
        let radius = dot_radius(look.size) * look.scale;
        let color = if self.platter && look.emerging { look.fill } else { look.ink };
        Some(Origin { dot: look.dot, radius, color, platter: self.platter.then_some(look) })
    }

    pub fn begin(&mut self, key: u64, platter: bool, continued: bool, limit: f64, now: f64, reduced: bool) -> f64 {
        if continued && self.key.is_some() && self.platter == platter {
            let from = self.look(now);
            self.step = from.map(|from| Move { from, start: now, span: 0.0 });
            (self.key, self.lifted, self.settled) = (Some(key), None, None);
            return now;
        }
        let origin = if continued { None } else { self.origin(now) };
        let span = match (platter, &origin) {
            _ if continued || reduced => 0.0,
            (true, None) => limit.min(0.285),
            (true, Some(Origin { platter: Some(_), .. })) => limit.min(0.35) * HOP,
            (true, Some(_)) => limit.min(0.35),
            (false, None) => 0.0,
            (false, Some(_)) => limit.min(0.28),
        };
        let extent = self.extent;
        let shown = (!platter && origin.is_none()).then_some(now);
        let travel = (platter || origin.is_some()).then_some(Travel { start: now, span, origin, course: None });
        *self = Cursor { key: Some(key), platter, shown, travel, extent, ..Cursor::default() };
        now + span
    }

    pub fn describe(&mut self, note: Note, now: f64, haste: bool, reduced: bool) {
        if self.key != Some(note.key) {
            return;
        }
        if let Some(travel) = self.travel.as_mut().filter(|travel| travel.course.is_none())
            && let Some(origin) = &travel.origin
        {
            let end = note.text.arrival(note.layout.rtl);
            let flight = Flight::new(origin, end, note.text.canvas);
            let leave = if self.platter { flight.leave(origin, end) } else { 0.0 };
            travel.course = Some((flight, leave));
        }
        if self.flying(now) {
            self.note = Some(note);
            return;
        }
        if self.lifted.is_some_and(|lifted| now >= lifted) {
            if self.settled.is_none() {
                self.step = self.look(now).map(|from| Move { from, start: now, span: 0.0 });
                self.settled = Some(note.resting());
            }
            self.note = Some(note);
            return;
        }
        if self.note.is_none_or(|known| known.layout != note.layout) || self.travel.is_some() {
            let from = self.look(now);
            let span = match self.platter {
                true if haste => STEP / HASTE,
                true => STEP,
                false => self.pause,
            };
            let span = if reduced { 0.0 } else { span };
            self.step = from.map(|from| Move { from, start: now, span });
            self.travel = None;
        }
        self.note = Some(note);
    }

    fn flying(&self, now: f64) -> bool {
        self.travel.as_ref().is_some_and(|travel| now < travel.start + travel.span)
    }

    fn look(&self, now: f64) -> Option<Platter> {
        let note = self.note?;
        if let Some(travel) = &self.travel {
            let radius = dot_radius(note.text.size) * BLOOM;
            let dot = note.text.arrival(note.layout.rtl);
            let body = Rect::new(dot.0 - radius, dot.1 - radius, radius * 2.0, radius * 2.0);
            if now >= travel.start + travel.span {
                return Some(Platter { body, dot, emerging: false, multiline: false, ..note.platter() });
            }
            return None;
        }
        if let Some(platter) = self.settled {
            if !platter.emerging || !self.platter {
                return Some(platter);
            }
            let from = self.step.map_or(platter.dot, |step| step.from.dot);
            let p = progress(now, self.lifted.unwrap_or(now), SETTLE);
            let dot = platter.settling(from, note.text.canvas, p);
            return Some(Platter { dot, ..platter });
        }
        let next = note.writing();
        let Some(step) = self.step else { return Some(next) };
        let p = progress(now, step.start, step.span);
        if self.platter {
            return Some(step.from.toward(&next, p));
        }
        let p = ease_out(p);
        Some(Platter { dot: (lerp(step.from.dot.0, next.dot.0, p), lerp(step.from.dot.1, next.dot.1, p)), ..next })
    }

    fn flown(&self, travel: &Travel, note: &Note, now: f64) -> Sprite {
        let p = progress(now, travel.start, travel.span);
        let size = note.text.size;
        let radius = dot_radius(size);
        let end = note.text.arrival(note.layout.rtl);
        let mut sprite =
            Sprite { ink: note.ink, fill: note.fill, size, flying: true, opacity: 1.0, ..Sprite::default() };
        if !self.platter {
            let (x, y) = travel.course.as_ref().map_or(end, |(flight, _)| flight.at(p * 0.8));
            return Sprite { x, y, radius, ..sprite };
        }
        sprite.platter = true;
        let hopping = travel.origin.is_some_and(|origin| origin.platter.is_some());
        let q = match p * HOP {
            _ if !hopping || p >= 1.0 => p,
            hop if hop <= 1.2 => hop / 1.5,
            hop => hop - 0.4,
        };
        let (mut seed, mut color, mut font, mut dot, mut w) = (radius * SEED, note.fill, size, end, q);
        if let (Some(origin), Some((flight, leave))) = (&travel.origin, &travel.course) {
            dot = flight.at(q);
            if q < *leave
                && let Some(platter) = origin.platter
            {
                return emerged(Sprite { flying: false, ..sprite }, Platter { dot, emerging: true, ..platter });
            }
            let k = ((q - leave) / (0.8 - leave).max(0.2)).min(1.0);
            let reached = ease_smoothstep(k);
            let from = origin.platter.filter(|_| *leave > 0.0).map_or(origin.color, |platter| platter.fill);
            color = blend(from, note.fill, reached);
            seed = lerp(origin.radius, radius, reached);
            font = lerp(origin.platter.map_or(origin.radius / 0.425, |platter| platter.size), size, reached);
            w = ((q - HOLD) / 0.32).max(0.0) * reached;
        }
        let grown = bloom(w);
        let half = lerp(seed, radius * BLOOM, grown);
        sprite.body = Rect::new(dot.0 - half, dot.1 - half, half * 2.0, half * 2.0);
        (sprite.corner, sprite.fill, sprite.size) = (half, color, font);
        (sprite.x, sprite.y) = dot;
        sprite.radius = grown * grown * radius;
        sprite.ink[3] *= ease_smoothstep((grown / 0.69).clamp(0.0, 1.0));
        if travel.origin.is_none() {
            let hidden = (1.0 - grown / 0.42).max(0.0);
            sprite.feather = hidden * hidden * half;
            sprite.reveal = 1.0 - hidden * hidden;
        }
        sprite
    }

    pub fn sprite(&mut self, now: f64) -> Option<Sprite> {
        let sprite = self.drawn(now);
        self.extent = sprite.map(|sprite| sprite.extent);
        sprite
    }

    fn drawn(&self, now: f64) -> Option<Sprite> {
        let (key, note) = (self.key?, self.note.as_ref()?);
        if !self.alive(now) {
            return None;
        }
        let mut sprite = match &self.travel {
            Some(travel) => self.flown(travel, note, now),
            None => {
                let look = self.look(now)?;
                let blank = Sprite { opacity: 1.0, platter: self.platter, ..Sprite::default() };
                if self.platter {
                    emerged(blank, look)
                } else {
                    let radius = dot_radius(look.size);
                    Sprite { ink: look.ink, size: look.size, x: look.dot.0, y: look.dot.1, radius, ..blank }
                }
            }
        };
        if self.travel.is_none() {
            sprite.mark = key;
        }
        if let Some(shown) = self.shown {
            let p = ease_in_out(progress(now, shown, FADE));
            sprite.opacity = ((p - 0.65) / 0.35).max(0.0);
            sprite.radius *= lerp(0.5, 1.0, p);
            sprite.softness = lerp(BLUR_IN, 0.0, p);
        }
        if let Some(end) = self.end().filter(|end| now > *end) {
            let p = progress(now, end, FADE);
            let eased = ease_in_out(p);
            sprite.opacity *= 1.0 - eased;
            sprite.radius *= lerp(1.0, 0.15, eased);
            sprite.softness = BLUR_OUT * p;
        }
        sprite.reach = dot_radius(sprite.size) * if sprite.bridged { 2.0 } else { 1.0 };
        sprite.extent = extent(&sprite);
        Some(sprite)
    }
}

fn emerged(mut sprite: Sprite, look: Platter) -> Sprite {
    let radius = dot_radius(look.size);
    (sprite.body, sprite.size, sprite.multiline) = (look.body, look.size, look.multiline);
    sprite.corner = corner(look.body, look.size, look.multiline);
    (sprite.fill, sprite.ink) = (look.fill, look.ink);
    (sprite.x, sprite.y) = look.dot;
    sprite.radius = radius * look.scale;
    if look.emerging {
        let bridge = Bridge { body: look.body, size: look.size, multiline: look.multiline, dot: look.dot };
        sprite.radius = radius * (1.0 - cover(look.distance(look.dot), radius));
        if let Some(strength) = bridge.strength() {
            (sprite.bridged, sprite.strength) = (true, strength);
        }
    }
    sprite
}

fn extent(sprite: &Sprite) -> Rect {
    let margin = if sprite.platter { shadow_margin(sprite.size) } else { 0.0 };
    let around = sprite.reach.max(sprite.radius) + sprite.softness * 2.0 + margin + 1.0;
    let (mut left, mut top) = (sprite.x - around, sprite.y - around);
    let (mut right, mut bottom) = (sprite.x + around, sprite.y + around);
    if sprite.platter {
        let body = sprite.body;
        (left, top) = (left.min(body.x - margin), top.min(body.y - margin));
        (right, bottom) = (right.max(body.max_x() + margin), bottom.max(body.max_y() + margin));
    }
    Rect::new(left, top, right - left, bottom - top)
}

#[derive(Clone, Debug, Default)]
pub struct Cursors {
    pub cursors: [Cursor; 2],
    pub reduced: bool,
    pub haste: Option<f64>,
    wholes: Vec<(u64, Rect)>,
    openings: Vec<(u64, Rect)>,
    dirty: Option<Rect>,
    drawn: [Option<u64>; 2],
    shifts: [Option<u64>; 4],
}

impl Cursors {
    pub fn reserve(&mut self, labels: usize) {
        self.wholes.reserve(labels);
        self.openings.reserve(labels);
    }

    pub fn describe(&mut self, note: Note, now: f64) {
        match self.wholes.iter_mut().find(|(key, _)| *key == note.key) {
            Some((_, whole)) => *whole = note.whole,
            None => self.wholes.push((note.key, note.whole)),
        }
        let body = note.layout.body;
        if body.width > 0.0 && body.height > 0.0 && self.opening(note.key).is_none() {
            self.openings.push((note.key, body));
        }
        let (haste, reduced) = (self.haste.is_some(), self.reduced);
        for cursor in &mut self.cursors {
            cursor.describe(note, now, haste, reduced);
        }
    }

    pub fn apart(&self, one: u64, other: u64) -> bool {
        let whole = |key: u64| self.wholes.iter().find(|(known, _)| *known == key).map(|(_, whole)| *whole);
        let (Some(one), Some(other)) = (whole(one), whole(other)) else { return false };
        one.max_x() <= other.x || other.max_x() <= one.x || one.max_y() <= other.y || other.max_y() <= one.y
    }

    pub fn opening(&self, key: u64) -> Option<Rect> {
        self.openings.iter().find(|(known, _)| *known == key).map(|(_, body)| *body)
    }

    pub fn keep(&mut self, mut known: impl FnMut(u64) -> bool) {
        self.wholes.retain(|(key, _)| known(*key));
        self.openings.retain(|(key, _)| known(*key));
    }

    pub fn sprite(&mut self, index: usize, now: f64) -> Option<Sprite> {
        let cursor = self.cursors.get_mut(index)?;
        let before = cursor.extent;
        let sprite = cursor.sprite(now);
        for rect in [before, sprite.map(|sprite| sprite.extent)].into_iter().flatten() {
            self.dirty = Some(self.dirty.map_or(rect, |dirty| union(dirty, rect)));
        }
        let label = sprite.filter(|sprite| sprite.platter).map(|sprite| sprite.mark);
        let drew = std::mem::replace(&mut self.drawn[index], label);
        self.shift(drew);
        self.shift(label);
        sprite
    }

    fn shift(&mut self, key: Option<u64>) {
        if key.is_none() || self.shifts.contains(&key) {
            return;
        }
        if let Some(slot) = self.shifts.iter_mut().find(|slot| slot.is_none()) {
            *slot = key;
        }
    }

    pub fn drop(&mut self, index: usize) {
        if let Some(extent) = std::mem::take(&mut self.cursors[index]).extent {
            self.dirty = Some(self.dirty.map_or(extent, |dirty| union(dirty, extent)));
        }
        let drew = self.drawn[index].take();
        self.shift(drew);
    }

    pub fn clear(&mut self) {
        self.drop(0);
        self.drop(1);
        self.haste = None;
        self.wholes.clear();
        self.openings.clear();
    }

    pub fn alive(&self, now: f64) -> bool {
        self.cursors.iter().any(|cursor| cursor.alive(now))
    }

    pub fn dirty(&mut self) -> Option<(Rect, [Option<u64>; 4])> {
        Some((self.dirty.take()?, std::mem::take(&mut self.shifts)))
    }
}

#[cfg(test)]
mod tests {
    use super::super::platter::Canvas;
    use super::*;

    const INK: Rgba = [1.0, 1.0, 1.0, 1.0];
    const FILL: Rgba = [0.0, 0.0, 0.0, 1.0];

    fn note(key: u64, x: f64) -> Note {
        let text = Text {
            size: 20.0,
            ascent: 19.0,
            descent: 5.0,
            line: 21.6,
            anchor: (x, 100.0),
            canvas: Canvas { width: 1280.0, height: 720.0 },
            platter: true,
        };
        let mut rows = [super::super::platter::Row { x: 0.0, baseline: 119.0, width: 80.0, trailing: 0.0, rtl: false }];
        text.place(&mut rows);
        let layout = text.layout(&rows).expect("one row");
        Note { key, text, layout, whole: layout.body, ink: INK, fill: FILL }
    }

    fn near(one: f64, other: f64) -> bool {
        (one - other).abs() < 1e-3
    }

    #[test]
    fn the_curves_match_their_known_values() {
        assert!(near(ease_out(0.5), 0.6846) && near(ease_in_out(0.25), 0.1292) && near(ease_in_out(0.5), 0.5));
        assert_eq!((ease_out(-1.0), ease_out(2.0)), (0.0, 1.0));
        assert!(bloom(0.0).abs() < 1e-12 && near(bloom(1.0), 1.0) && near(bloom(0.5), 0.6904));
    }

    #[test]
    fn a_first_platter_blooms_for_285_ms_then_belongs_to_the_label() {
        let mut cursor = Cursor::default();
        assert_eq!(cursor.begin(7, true, false, f64::INFINITY, 1.0, false), 1.285);
        cursor.describe(note(7, 200.0), 1.0, false, false);
        let first = cursor.sprite(1.0).expect("the bloom has begun");
        assert!(first.flying && first.mark == 0 && first.radius < 1e-9 && near(first.body.width, 8.5 * 0.72 * 2.0));
        let last = cursor.sprite(1.285).expect("the bloom is done");
        assert!(near(last.radius, 8.5) && near(last.body.width, 8.5 * 1.63 * 2.0) && near(last.reveal, 1.0));
        cursor.describe(note(7, 200.0), 1.3, false, false);
        let writing = cursor.sprite(1.4).expect("the platter opened");
        assert!(!writing.flying && writing.mark == 7 && writing.body == note(7, 200.0).layout.body);
    }

    #[test]
    fn a_lifted_cursor_settles_lingers_and_fades() {
        let mut cursor = Cursor::default();
        cursor.begin(7, true, false, f64::INFINITY, 1.0, false);
        for now in [1.0, 1.3, 1.4] {
            cursor.describe(note(7, 200.0), now, false, false);
        }
        cursor.lifted = Some(1.4);
        cursor.describe(note(7, 200.0), 1.4, false, false);
        let end = 1.4 + 0.68 + 1.0;
        assert_eq!(cursor.sprite(end - 0.01).expect("it lingers").opacity, 1.0);
        let fading = cursor.sprite(end + 0.075).expect("it fades");
        assert!(near(fading.opacity, 0.5) && near(fading.softness, 1.5));
        assert!(cursor.sprite(end + 0.15).is_none() && !cursor.alive(end + 0.15));
    }

    #[test]
    fn a_lingering_cursor_flies_to_the_next_label_and_stays_put_without_motion() {
        for (reduced, arrival) in [(false, 1.6 + 0.49), (true, 1.6)] {
            let mut cursor = Cursor::default();
            cursor.begin(7, true, false, f64::INFINITY, 1.0, false);
            for now in [1.0, 1.3, 1.4] {
                cursor.describe(note(7, 200.0), now, false, false);
            }
            cursor.lifted = Some(1.4);
            cursor.describe(note(7, 200.0), 1.4, false, false);
            let ready = cursor.begin(8, true, false, f64::INFINITY, 1.6, reduced);
            assert!(near(ready, arrival), "{ready}");
        }
    }
}
