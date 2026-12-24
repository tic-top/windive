use serde_json::{Value, json};

use crate::ui::copy::text;

pub const DAY_MINUTES: i64 = 480;
pub const MEETING_MINUTES: i64 = 30;
const LATEST: i64 = DAY_MINUTES - MEETING_MINUTES;
const OPENING_HOUR: i64 = 9;

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Variant {
    FirstDay,
    NextDay,
    NextDayScroll,
}

impl Variant {
    pub fn parse(name: &str) -> Option<Self> {
        match name {
            "first_day" => Some(Self::FirstDay),
            "next_day" => Some(Self::NextDay),
            "next_day_scroll" => Some(Self::NextDayScroll),
            _ => None,
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Day {
    First,
    Second,
}

pub struct Event {
    pub owner: usize,
    pub name: &'static str,
    pub start: i64,
    pub end: i64,
}

const OWNERS: [&str; 3] = ["You", "Mina", "Theo"];

pub fn events(variant: Variant, day: Day) -> [Event; 9] {
    let event = |owner, name, start, end| Event { owner, name, start, end };
    match day {
        Day::First => {
            let open = variant == Variant::FirstDay;
            [
                event(0, "Deep work", 0, 90),
                event(0, "Lunch", 195, 255),
                event(0, "Inbox", 345, 420),
                event(1, "Roadmap", 75, if open { 120 } else { 150 }),
                event(1, "Hiring", 270, 330),
                event(1, "Wrap-up", 420, 480),
                event(2, "Support", 30, 75),
                event(2, "Budget", if open { 150 } else { 135 }, 210),
                event(2, "Sketches", 315, 375),
            ]
        }
        Day::Second => {
            let late = match variant {
                Variant::FirstDay => 405,
                Variant::NextDay => 420,
                Variant::NextDayScroll => 390,
            };
            let next = variant == Variant::NextDay;
            [
                event(0, "Drafting", 30, 105),
                event(0, "Lunch", 210, 255),
                event(0, "Research", 300, late),
                event(1, "Check-in", 0, 45),
                event(1, "Testing", if next { 150 } else { 120 }, 195),
                event(1, "Notes", 420, 480),
                event(2, "Metrics", 90, if next { 120 } else { 150 }),
                event(2, "Errands", 180, 225),
                event(2, "Rehearsal", 255, 330),
            ]
        }
    }
}

pub fn valid(start: i64, variant: Variant, day: Day) -> bool {
    (0..=LATEST).contains(&start)
        && events(variant, day).iter().all(|event| start + MEETING_MINUTES <= event.start || start >= event.end)
}

pub fn clock(minutes: i64) -> String {
    let hour = minutes / 60 + OPENING_HOUR;
    let hour = if hour > 12 { hour - 12 } else { hour };
    let half = if minutes < 180 { "AM" } else { "PM" };
    match minutes % 60 {
        0 => format!("{hour} {half}"),
        minute => format!("{hour}:{minute:02} {half}"),
    }
}

fn span(start: i64, end: i64) -> String {
    format!("{} – {}", clock(start), clock(end))
}

pub struct Calendar {
    variant: Variant,
    day: Day,
    start: Option<i64>,
    saved: bool,
}

impl Calendar {
    pub fn new(variant: Variant) -> Self {
        Self { variant, day: Day::First, start: None, saved: false }
    }

    pub fn show(&mut self, day: Day) {
        if !self.saved && self.day != day {
            self.day = day;
            self.start = None;
        }
    }

    pub fn select(&mut self, y: f64) {
        if !self.saved {
            self.start = Some((y as i64 / MEETING_MINUTES * MEETING_MINUTES).clamp(0, LATEST));
        }
    }

    pub fn nudge(&mut self, later: bool) {
        if !self.saved {
            let step = if later { MEETING_MINUTES } else { -MEETING_MINUTES };
            self.start = Some((self.start.unwrap_or(-MEETING_MINUTES) + step).clamp(0, LATEST));
        }
    }

    fn fits(&self) -> bool {
        self.start.is_some_and(|start| valid(start, self.variant, self.day))
    }

    pub fn schedule(&mut self) {
        if self.fits() {
            self.saved = true;
        }
    }

    pub fn complete(&self) -> bool {
        self.saved
    }

    pub fn view(&self) -> Value {
        let conflict = self.start.is_some() && !self.fits();
        let events: Vec<_> = events(self.variant, self.day)
            .iter()
            .map(|event| {
                json!({"owner": event.owner, "name": event.name, "start": event.start, "end": event.end,
                    "label": format!("{}, {}, {}", OWNERS[event.owner], event.name, span(event.start, event.end))})
            })
            .collect();
        let hours: Vec<_> =
            (0..=DAY_MINUTES / 60).map(|hour| json!({"at": hour * 60, "label": clock(hour * 60)})).collect();
        json!({
            "title": text("setup.practice.calendar.title", &[]),
            "date": text(if self.day == Day::First { "setup.practice.calendar.first" } else { "setup.practice.calendar.second" }, &[]),
            "second": self.day == Day::Second,
            "canMove": !self.saved,
            "owners": OWNERS,
            "minutes": DAY_MINUTES,
            "length": MEETING_MINUTES,
            "hours": hours,
            "events": events,
            "start": self.start,
            "selection": self.start.map(|start| span(start, start + MEETING_MINUTES)),
            "conflict": conflict,
            "status": match self.start {
                None => text("setup.practice.calendar.none", &[]),
                Some(_) if conflict => text("setup.practice.calendar.conflict", &[]),
                Some(start) => span(start, start + MEETING_MINUTES),
            },
            "saved": self.saved,
            "schedule": {
                "title": text(if self.saved { "setup.practice.calendar.scheduled" } else { "setup.practice.calendar.schedule" }, &[]),
                "enabled": !self.saved && self.fits(),
            },
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn every_variant_has_one_free_slot_on_its_own_day() {
        for (variant, day, start) in [
            (Variant::FirstDay, Day::First, 120),
            (Variant::NextDay, Day::Second, 120),
            (Variant::NextDayScroll, Day::Second, 390),
        ] {
            for shown in [Day::First, Day::Second] {
                let free: Vec<_> = (0..=LATEST).step_by(30).filter(|at| valid(*at, variant, shown)).collect();
                assert_eq!(free, if shown == day { vec![start] } else { vec![] }, "{variant:?} {shown:?}");
            }
        }
    }
}
