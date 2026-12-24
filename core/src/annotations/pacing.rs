pub const SPEED: f64 = 4.0;
pub const SPEEDS: std::ops::RangeInclusive<f64> = 0.25..=4.0;
pub const TRAVEL_SPEED: f64 = 1000.0;
pub const CATCH_UP: f64 = 0.25;
pub const CHARACTERS_PER_SECOND: f64 = 120.0;
const FRAME_LIMIT: f64 = 0.05;
const SMOOTHING: f64 = 0.035;

#[derive(Clone, Debug)]
pub(super) struct Pacing {
    last: Option<f64>,
    deadline: Option<f64>,
    speed: f64,
}

impl Default for Pacing {
    fn default() -> Self {
        Pacing { last: None, deadline: None, speed: 1.0 }
    }
}

impl Pacing {
    pub fn until(last: f64, deadline: f64) -> Self {
        Pacing { last: Some(last), deadline: Some(deadline), ..Pacing::default() }
    }

    pub fn deadline(&self) -> Option<f64> {
        self.deadline
    }

    pub fn step(&mut self, now: f64, backlog: f64) -> (f64, f64) {
        let last = self.last.unwrap_or(now);
        self.last = Some(now.max(last));
        if now <= last {
            return (0.0, 1.0);
        }
        let step = (now - last).min(FRAME_LIMIT);
        if self.deadline.is_none() && backlog > CATCH_UP {
            self.deadline = Some(last + CATCH_UP);
        }
        let target = self.deadline.map_or(1.0, |deadline| (backlog / step.max(deadline - last - SMOOTHING)).max(1.0));
        let speed = self.speed + (target - self.speed) * (1.0 - (-step / SMOOTHING).exp());
        let average = (self.speed + speed) / 2.0;
        self.speed = speed;
        (step, average)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn budget(pacing: &mut Pacing, now: f64, backlog: f64) -> f64 {
        let (seconds, rate) = pacing.step(now, backlog);
        seconds * rate
    }

    fn seconds_to_drain(mut backlog: f64) -> f64 {
        let mut pacing = Pacing::default();
        let mut now = 0.0;
        while backlog > 0.0 {
            backlog -= budget(&mut pacing, now, backlog);
            now += 1.0 / 60.0;
        }
        now
    }

    #[test]
    fn a_short_backlog_plays_at_its_own_speed() {
        assert!((seconds_to_drain(0.2) - 0.2).abs() < 0.04);
    }

    #[test]
    fn a_long_backlog_catches_up_in_about_a_quarter_second() {
        for backlog in [0.5, 2.0, 30.0] {
            let elapsed = seconds_to_drain(backlog);
            assert!((0.2..0.36).contains(&elapsed), "{backlog} s took {elapsed} s");
        }
    }

    #[test]
    fn a_stalled_host_advances_at_most_one_frame_limit() {
        let mut pacing = Pacing::default();
        assert_eq!(budget(&mut pacing, 0.0, 0.2), 0.0);
        assert_eq!(budget(&mut pacing, 9.0, 0.2), FRAME_LIMIT);
        assert_eq!(budget(&mut pacing, 8.0, 0.2), 0.0);
    }
}
