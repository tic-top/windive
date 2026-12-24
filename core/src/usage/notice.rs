use std::collections::BTreeSet;

use serde_json::{Value, json};

use super::limit::{CreditWarning, REACHED, Recovery, UsageLimit, Window};
use crate::ui::copy;

pub const CONFIRMATION: i64 = 50;
const FIRST_STEP: i64 = 10;
const LAST_STEP: i64 = 90;
const SAME_PERIOD_SECONDS: i64 = 60;
const DAY: i64 = 86_400;

#[derive(Clone, Copy, Debug)]
pub struct Offsets {
    pub reset: i64,
    pub now: i64,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Period {
    pub seconds: Option<i64>,
    pub expires_at: Option<i64>,
    pub trial: bool,
    pub will_reset: bool,
}

impl Period {
    fn of(window: &Window) -> Self {
        Self {
            seconds: Some(window.seconds),
            expires_at: Some(window.resets_at),
            trial: window.trial,
            will_reset: window.will_reset,
        }
    }

    fn matches(&self, other: &Self) -> bool {
        self.seconds == other.seconds
            && self.trial == other.trial
            && self
                .expires_at
                .zip(other.expires_at)
                .is_some_and(|(mine, theirs)| (mine - theirs).abs() <= SAME_PERIOD_SECONDS)
    }
}

#[derive(Clone, Debug)]
struct Dismissed {
    account: String,
    period: Period,
    thresholds: BTreeSet<i64>,
}

#[derive(Clone, Debug, Default)]
pub struct Dismissals(Vec<Dismissed>);

impl Dismissals {
    pub fn insert(&mut self, account: &str, period: Period, thresholds: BTreeSet<i64>) {
        match self.0.iter_mut().find(|known| known.account == account && known.period.matches(&period)) {
            Some(known) => known.thresholds.extend(thresholds),
            None => self.0.push(Dismissed { account: account.to_owned(), period, thresholds }),
        }
    }

    fn contains(&self, account: &str, period: &Period, threshold: i64) -> bool {
        self.0.iter().any(|known| {
            known.account == account && known.period.matches(period) && known.thresholds.contains(&threshold)
        })
    }

    pub fn follow(&mut self, limit: &UsageLimit, account: &str, now: f64) {
        let windows = limit.active_windows(now);
        self.0.retain_mut(|known| {
            if known.period.expires_at.is_none_or(|expires| now >= expires as f64) {
                return false;
            }
            if known.account != account {
                return true;
            }
            if known.period.seconds.is_none() {
                return windows.iter().all(|window| window.used >= LAST_STEP);
            }
            if let Some(current) = windows.iter().map(|window| Period::of(window)).find(|now| known.period.matches(now)) {
                known.period = current;
            }
            true
        });
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Notice {
    pub period: Period,
    pub used: i64,
    pub threshold: i64,
    pub credit: Option<CreditWarning>,
    pub recovery: Option<Recovery>,
}

fn exhausted(limit: &UsageLimit, now: f64) -> Option<Notice> {
    if !limit.reached {
        return None;
    }
    let period = match (&limit.primary, &limit.secondary) {
        (Some(primary), Some(secondary)) if primary.used >= REACHED && secondary.used >= REACHED => {
            let mut matched =
                [primary, secondary].into_iter().filter(|window| Some(window.resets_at) == limit.exhausted_reset_at);
            match (matched.next(), matched.next()) {
                (Some(window), None) => Period::of(window),
                _ => Period {
                    seconds: None,
                    expires_at: Some(primary.resets_at.max(secondary.resets_at)),
                    trial: primary.trial && secondary.trial,
                    will_reset: primary.will_reset && secondary.will_reset,
                },
            }
        }
        _ => Period::of(limit.active_windows(now).into_iter().find(|window| window.used >= REACHED)?),
    };
    period.expires_at.is_some_and(|expires| now < expires as f64).then_some(Notice {
        period,
        used: REACHED,
        threshold: REACHED,
        credit: None,
        recovery: limit.recovery,
    })
}

pub fn choose(limit: &UsageLimit, account: &str, now: f64, dismissals: &Dismissals) -> Option<Notice> {
    let mut windows = limit.active_windows(now);
    windows.sort_by_key(|window| std::cmp::Reverse((window.used, window.seconds)));
    let blocked = limit.reached && windows.first().is_some_and(|window| window.used >= REACHED);
    let undismissed = |notice: &Notice| !dismissals.contains(account, &notice.period, notice.threshold);
    let step = |window: &Window, threshold: i64| Notice {
        period: Period::of(window),
        used: window.used.min(REACHED),
        threshold,
        credit: None,
        recovery: None,
    };
    if !blocked || limit.has_credits {
        let confirmation = windows
            .iter()
            .filter(|window| window.used >= CONFIRMATION)
            .map(|window| step(window, CONFIRMATION))
            .find(undismissed);
        if confirmation.is_some() {
            return confirmation;
        }
    }
    if blocked {
        return exhausted(limit, now).filter(undismissed);
    }
    windows
        .iter()
        .filter(|window| window.used >= FIRST_STEP)
        .map(|window| step(window, (window.used.min(REACHED) / 10 * 10).min(LAST_STEP)))
        .find(undismissed)
}

impl Notice {
    pub fn credit(warning: CreditWarning) -> Self {
        Self {
            period: Period { seconds: None, expires_at: None, trial: false, will_reset: true },
            used: REACHED,
            threshold: REACHED,
            credit: Some(warning),
            recovery: None,
        }
    }

    pub fn confirms(&self) -> bool {
        self.threshold == CONFIRMATION
    }

    fn reset(&self, now: f64, offsets: Offsets) -> Option<String> {
        if !self.period.will_reset || self.credit.is_some() {
            return None;
        }
        if self.recovery.is_none() && self.period.seconds.is_none() {
            return None;
        }
        let (today, time) = moment(self.period.expires_at?, now, offsets)?;
        Some(if today && self.recovery.is_none() { copy::text("usage.at", &[("time", json!(time))]) } else { time })
    }

    fn text(&self, paused: bool, reset: Option<&str>) -> String {
        if let Some(warning) = &self.credit {
            return warning.text.clone();
        }
        let reached = self.threshold == REACHED;
        let trial = self.period.trial;
        if self.recovery.is_some() {
            return match reset {
                Some(time) => copy::text("usage.outUntil", &[("time", json!(time))]),
                None if trial => copy::text("usage.trialReached", &[]),
                None => copy::text("usage.out", &[]),
            };
        }
        let left = match REACHED - self.used {
            0 => "<1%".to_owned(),
            left => format!("{left}%"),
        };
        if trial {
            return match (reached, paused) {
                (true, _) => copy::text("usage.trialReached", &[]),
                (false, true) => copy::text("usage.trialPaused", &[("left", json!(left))]),
                (false, false) => copy::text("usage.trialLeft", &[("left", json!(left))]),
            };
        }
        let Some(seconds) = self.period.seconds else { return copy::text("usage.reached", &[]) };
        let name = window_name(seconds);
        match (reached, paused) {
            (true, _) => copy::text("usage.windowReached", &[("window", json!(name))]),
            (false, true) => {
                copy::text("usage.paused", &[("left", json!(left)), ("window", json!(name.to_lowercase()))])
            }
            (false, false) => copy::text("usage.left", &[("window", json!(name)), ("left", json!(left))]),
        }
    }

    pub fn view(&self, awaiting: bool, account: &str, now: f64, offsets: Offsets) -> Value {
        let reset = self.reset(now, offsets);
        let paused = awaiting && self.confirms();
        let (action, url) = match self.recovery {
            _ if paused => (Some("usage.continue"), None),
            Some(recovery) => (Some(recovery.copy_id()), Some(recovery.url(account))),
            None => (None, None),
        };
        json!({
            "message": self.text(paused, reset.as_deref()),
            "detail": reset.filter(|_| self.recovery.is_none())
                .map(|time| copy::text("usage.resets", &[("time", json!(time))])),
            "actionTitle": action.map(|id| copy::text(id, &[])),
            "link": url,
            "dismissible": !paused,
        })
    }
}

fn window_name(seconds: i64) -> String {
    match seconds {
        86_400 => copy::text("usage.daily", &[]),
        604_800 => copy::text("usage.weekly", &[]),
        2_592_000 => copy::text("usage.monthly", &[]),
        _ if seconds % 3600 == 0 => copy::text("usage.hours", &[("count", json!(seconds / 3600))]),
        _ if seconds % 60 == 0 => copy::text("usage.minutes", &[("count", json!(seconds / 60))]),
        _ => copy::text("usage.seconds", &[("count", json!(seconds))]),
    }
}

fn moment(at: i64, now: f64, offsets: Offsets) -> Option<(bool, String)> {
    if at as f64 <= now {
        return None;
    }
    let local = at + offsets.reset;
    let day = local.div_euclid(DAY);
    let today = (now.floor() as i64 + offsets.now).div_euclid(DAY);
    let minutes = local.rem_euclid(DAY) / 60;
    let hour = minutes / 60;
    let clock = format!(
        "{}:{:02} {}",
        if hour % 12 == 0 { 12 } else { hour % 12 },
        minutes % 60,
        if hour < 12 { "AM" } else { "PM" }
    );
    if day == today {
        return Some((true, clock));
    }
    if day < today + 7 {
        let weekday = ["Thu", "Fri", "Sat", "Sun", "Mon", "Tue", "Wed"][day.rem_euclid(7) as usize];
        return Some((false, format!("{weekday} {clock}")));
    }
    let (month, date) = month_and_day(day);
    Some((false, format!("{month} {date} at {clock}")))
}

fn month_and_day(days: i64) -> (&'static str, i64) {
    let shifted = days + 719_468;
    let day_of_era = shifted.rem_euclid(146_097);
    let year_of_era = (day_of_era - day_of_era / 1460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let shifted_month = (5 * day_of_year + 2) / 153;
    let names = ["Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec", "Jan", "Feb"];
    (names[shifted_month as usize], day_of_year - (153 * shifted_month + 2) / 5 + 1)
}
