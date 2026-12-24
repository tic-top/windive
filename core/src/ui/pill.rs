use serde::{Deserialize, Serialize};

pub const DELAY: f64 = 0.5;
pub const MINIMUM: f64 = 0.5;
pub const STANDBY: f64 = 0.5;
pub const BLOSSOM: f64 = 1.0;

#[derive(Clone, Debug, Deserialize, PartialEq)]
#[serde(tag = "kind", rename_all = "camelCase", rename_all_fields = "camelCase")]
pub enum Activity {
    Working { session: Option<String>, submitted_at: Option<f64> },
    Idle { session: Option<String> },
    Standby { session: String },
    Paused { session: String },
    None,
}

#[derive(Clone, Debug, Default, Deserialize, PartialEq, Serialize)]
#[serde(tag = "state", rename_all = "camelCase")]
pub enum Pill {
    Blossom {
        until: f64,
    },
    Delaying {
        session: Option<String>,
        until: f64,
    },
    Visible {
        session: Option<String>,
        since: f64,
    },
    ReturningToStandby {
        session: String,
        until: f64,
    },
    #[default]
    Hidden,
}

impl Pill {
    pub fn is_visible(&self) -> bool {
        matches!(self, Pill::Visible { .. } | Pill::ReturningToStandby { .. })
    }

    pub fn deadline(&self, activity: &Activity) -> Option<f64> {
        match self {
            Pill::Blossom { until } | Pill::Delaying { until, .. } | Pill::ReturningToStandby { until, .. } => {
                Some(*until)
            }
            Pill::Visible { since, .. } if matches!(activity, Activity::Idle { .. }) => Some(since + MINIMUM),
            Pill::Visible { .. } | Pill::Hidden => None,
        }
    }

    pub fn next(self, activity: &Activity, now: f64) -> Pill {
        match activity {
            Activity::Working { session, submitted_at } => self.working(session, *submitted_at, now),
            Activity::Idle { session } => match self {
                Pill::Visible { session: shown, since } if shown == *session && now < since + MINIMUM => {
                    Pill::Visible { session: shown, since }
                }
                Pill::ReturningToStandby { session: shown, until }
                    if Some(&shown) == session.as_ref() && now < until =>
                {
                    Pill::ReturningToStandby { session: shown, until }
                }
                _ => Pill::Hidden,
            },
            Activity::Standby { session } => match self {
                Pill::Visible { session: Some(shown), .. } if shown == *session => {
                    Pill::ReturningToStandby { session: shown, until: now + STANDBY }
                }
                Pill::ReturningToStandby { session: shown, until } if shown == *session && now < until => {
                    Pill::ReturningToStandby { session: shown, until }
                }
                _ => Pill::Hidden,
            },
            Activity::Paused { session } => match self {
                Pill::Visible { session: Some(shown), since } if shown == *session => {
                    Pill::Visible { session: Some(shown), since }
                }
                Pill::ReturningToStandby { session: shown, until } if shown == *session && now < until => {
                    Pill::Visible { session: Some(shown), since: now }
                }
                _ => Pill::Hidden,
            },
            Activity::None => Pill::Hidden,
        }
    }

    fn working(self, session: &Option<String>, submitted_at: Option<f64>, now: f64) -> Pill {
        let continues = |shown: &Option<String>| shown.is_none() || shown == session;
        let session = session.clone();
        let until = match self {
            Pill::Blossom { until } if now < until => return Pill::Blossom { until },
            Pill::Blossom { .. } => return Pill::Visible { session, since: now },
            Pill::Visible { session: shown, since } if continues(&shown) => return Pill::Visible { session, since },
            Pill::ReturningToStandby { session: shown, until } if session.as_ref() == Some(&shown) && now < until => {
                return Pill::Visible { session, since: now };
            }
            Pill::Delaying { session: shown, until } if continues(&shown) => {
                submitted_at.map_or(until, |at| until.min(at + DELAY))
            }
            _ => submitted_at.unwrap_or(now) + DELAY,
        };
        if now < until { Pill::Delaying { session, until } } else { Pill::Visible { session, since: now } }
    }
}
