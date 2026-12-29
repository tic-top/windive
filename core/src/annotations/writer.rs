use super::board::{Mark, Surface};
use super::cursor::Cursors;
use super::ink;
use super::pacing::{CATCH_UP, CHARACTERS_PER_SECOND, Pacing};

const PLATTER_INTERVAL: f64 = 0.012;
const PLATTER_CATCH_UP: f64 = 0.55;
const HASTE: f64 = 1.22;
const STEP: f64 = 0.05;
const CROWD: usize = 4;
const TOLERANCE: f64 = 1e-9;

fn stage(pending: usize) -> f64 {
    (0.16 / pending as f64 + 0.08) / HASTE
}

#[derive(Clone, Debug)]
struct Hand {
    platter: bool,
    due: f64,
    pacing: Option<Pacing>,
    frames: Option<i64>,
    wake: Option<f64>,
}

impl Hand {
    fn new(platter: bool, due: f64) -> Self {
        Hand { platter, due, pacing: None, frames: None, wake: None }
    }

    fn step(&mut self, remaining: i64, stage: Option<f64>, now: f64) -> (i64, f64) {
        let interval = if self.platter { PLATTER_INTERVAL } else { 1.0 / CHARACTERS_PER_SECOND };
        if let Some(stage) = stage {
            let frames = self.frames.unwrap_or_else(|| ((stage / (interval / HASTE)).round() as i64).max(1));
            self.frames = Some((frames - 1).max(1));
            let late = (now - self.wake.unwrap_or(now)).clamp(0.0, interval);
            let delay = (interval + late) / HASTE - late;
            self.wake = Some(now + delay);
            return (((remaining + frames / 2) / frames).max(1).min(remaining), delay);
        }
        let catch_up = if self.platter { PLATTER_CATCH_UP } else { CATCH_UP };
        let pacing = self.pacing.get_or_insert_with(|| Pacing::until(now - interval, now + catch_up));
        if pacing.deadline().is_some_and(|deadline| deadline <= now + interval) {
            return (remaining, 0.0);
        }
        let (seconds, average) = pacing.step(now, interval * remaining as f64);
        let budget = seconds * average;
        let count = if self.platter { average } else { budget / interval }.round() as i64;
        let count = count.max(1).min(remaining);
        (count, (interval * count as f64 / average).min(interval))
    }
}

#[derive(Clone, Debug, Default)]
pub(super) struct Writers {
    pub cursors: Cursors,
    hands: [Option<Hand>; 2],
}

fn writes(mark: &Mark) -> bool {
    mark.motion.is_some_and(|motion| motion.tool == ink::TEXT)
}

fn continued(mark: &Mark) -> bool {
    mark.motion.is_some_and(|motion| motion.drawn > 0.0)
}

pub(super) fn has_platter(mark: &Mark) -> bool {
    mark.value.get("label").is_some_and(|label| label.get("background").is_some_and(|fill| !fill.is_null()))
}

impl Writers {
    pub fn expect(&mut self, marks: &[Mark]) {
        self.cursors.reserve(marks.iter().filter(|mark| writes(mark)).count());
    }

    pub fn clear(&mut self) {
        self.cursors.clear();
        self.hands = [None, None];
    }

    fn assign(&mut self, marks: &[Mark], now: f64) {
        let waiting = || marks.iter().filter(|mark| writes(mark));
        let crowd = waiting().count();
        self.cursors.keep(|key| waiting().any(|mark| mark.key == key));
        if crowd == 0 {
            self.cursors.haste = None;
        } else if self.cursors.haste.is_none() && crowd >= CROWD {
            self.cursors.haste = Some(stage(crowd));
        }
        for index in 0..2 {
            let cursor = &self.cursors.cursors[index];
            let Some(key) = cursor.key else { continue };
            let lost = if cursor.lifted.is_none() {
                !waiting().any(|mark| mark.key == key)
            } else {
                !marks.iter().any(|mark| mark.key == key)
            };
            if lost {
                self.hands[index] = None;
                if !waiting().any(|mark| continued(mark) && !self.held(mark.key)) {
                    self.cursors.drop(index);
                }
            }
        }
        for index in 0..2 {
            if self.busy(index, now) {
                continue;
            }
            let other = self.busy(1 - index, now).then(|| self.cursors.cursors[1 - index].key).flatten();
            let free = || waiting().filter(|mark| !self.held(mark.key));
            let Some(next) = free().find(|mark| continued(mark)).or_else(|| free().next()) else { continue };
            if other.is_some_and(|other| crowd < CROWD || !self.cursors.apart(other, next.key)) {
                continue;
            }
            let platter = has_platter(next);
            let limit = self.cursors.haste.unwrap_or(f64::INFINITY);
            let reduced = self.cursors.reduced;
            let ready = self.cursors.cursors[index].begin(next.key, platter, continued(next), limit, now, reduced);
            self.hands[index] = Some(Hand::new(platter, ready));
        }
    }

    fn held(&self, key: u64) -> bool {
        self.cursors.cursors.iter().any(|cursor| cursor.key == Some(key))
    }

    fn busy(&self, index: usize, now: f64) -> bool {
        self.hands[index].is_some() && self.cursors.cursors[index].busy(now)
    }

    fn writing(&self, index: usize) -> bool {
        self.hands[index].is_some() && self.cursors.cursors[index].lifted.is_none()
    }

    pub fn write(&mut self, marks: &mut [Mark], now: f64, report: &mut impl FnMut(u64, f64, f64) -> bool) -> bool {
        self.assign(marks, now);
        for index in 0..2 {
            if !self.writing(index) {
                continue;
            }
            let (Some(hand), Some(key)) = (&mut self.hands[index], self.cursors.cursors[index].key) else { continue };
            if now + TOLERANCE < hand.due {
                continue;
            }
            let Some(mark) = marks.iter_mut().find(|mark| mark.key == key) else { continue };
            let Some(motion) = mark.motion.as_mut() else { continue };
            let before = (motion.drawn, hand.clone());
            let remaining = (motion.length - motion.drawn) as i64;
            let (count, delay) = if remaining > 0 { hand.step(remaining, self.cursors.haste, now) } else { (0, 0.0) };
            let pace = if self.cursors.haste.is_some() { HASTE } else { 1.0 };
            let delay = if hand.platter { delay.max(STEP / pace) } else { delay };
            mark.times = Some((mark.times.map_or(now, |(start, _)| start), now));
            motion.drawn += count as f64;
            let motion = *motion;
            if !report(key, motion.reach(&mark.value, motion.drawn), motion.reach(&mark.value, motion.length)) {
                mark.motion.as_mut().expect("the mark is being written").drawn = before.0;
                *hand = before.1;
                return false;
            }
            hand.due = now + delay;
            let cursor = &mut self.cursors.cursors[index];
            cursor.pause = delay;
            if motion.drawn >= motion.length {
                mark.motion = None;
                cursor.lifted = Some(hand.due);
            }
        }
        true
    }
}

impl Surface {
    pub fn write(&mut self, now: f64, report: &mut impl FnMut(u64, f64, f64) -> bool) -> bool {
        if self.marks.iter().any(|mark| mark.motion.is_some_and(|motion| motion.tool != ink::TEXT)) {
            for index in 0..2 {
                if !self.writers.writing(index) {
                    self.writers.cursors.drop(index);
                }
            }
        }
        self.writers.write(&mut self.marks, now, report)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn write(platter: bool, length: i64, stage: Option<f64>) -> (Vec<i64>, f64) {
        let (mut hand, mut now, mut left, mut counts) = (Hand::new(platter, 0.0), 0.0, length, Vec::new());
        while left > 0 {
            let (count, delay) = hand.step(left, stage, now);
            assert!(count >= 1 && count <= left);
            left -= count;
            counts.push(count);
            now += delay;
        }
        (counts, now)
    }

    #[test]
    fn a_short_label_is_written_one_character_at_a_time() {
        let (counts, span) = write(true, 5, None);
        assert_eq!(counts, [1; 5]);
        assert!((span - 5.0 * 0.012).abs() < 1e-9, "{span}");
        let (counts, span) = write(false, 5, None);
        assert_eq!(counts, [1; 5]);
        assert!((span - 5.0 / 120.0).abs() < 1e-9, "{span}");
    }

    #[test]
    fn a_long_label_catches_up_by_its_deadline() {
        for (platter, limit) in [(true, 0.55), (false, 0.25)] {
            let (counts, span) = write(platter, 600, None);
            assert!(counts[0] > 1 && span <= limit + 1e-9 && span > limit * 0.8, "{span} {counts:?}");
        }
    }

    #[test]
    fn a_crowd_shares_the_time_between_labels() {
        assert!((stage(4) - 0.12 / 1.22).abs() < 1e-12 && stage(8) < stage(4));
        let (_, span) = write(true, 40, Some(stage(4)));
        assert!((span - stage(4)).abs() < PLATTER_INTERVAL, "{span}");
    }
}
