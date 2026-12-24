use serde_json::{Value, json};

const SHORTEST: f64 = 24.0;
const LINE: f64 = 16.0;

pub struct Scroll {
    pub container: f64,
    pub content: f64,
    pub inset: f64,
    pub at: f64,
}

pub enum Move {
    Press { y: f64 },
    Drag { y: f64, grab: f64 },
    Wheel { delta: f64, precise: bool },
    Show { top: f64, bottom: f64, anchor: Option<f64> },
}

impl Scroll {
    fn furthest(&self) -> f64 {
        (self.content - self.container).max(0.0)
    }

    fn track(&self) -> f64 {
        self.container - 2.0 * self.inset
    }

    fn thumb(&self) -> f64 {
        (self.container / self.content * self.track()).max(SHORTEST)
    }

    fn fraction(&self) -> f64 {
        if self.furthest() > 0.0 { (self.at / self.furthest()).clamp(0.0, 1.0) } else { 0.0 }
    }

    fn offset(&self) -> f64 {
        (self.track() - self.thumb()) * self.fraction()
    }

    pub fn apply(&mut self, step: Move) -> Option<f64> {
        let (y, grab) = match step {
            Move::Press { y } => {
                let within = y - self.offset();
                (y, if (0.0..=self.thumb()).contains(&within) { within } else { self.thumb() / 2.0 })
            }
            Move::Drag { y, grab } => (y, grab),
            Move::Wheel { delta, precise } => {
                self.at = (self.at - delta * if precise { 1.0 } else { LINE }).clamp(0.0, self.furthest());
                return None;
            }
            Move::Show { top, bottom, anchor } => {
                let place = match anchor {
                    Some(anchor) => top + (bottom - top - self.container) * anchor,
                    None => self.at.max(bottom - self.container).min(top),
                };
                self.at = place.clamp(0.0, self.furthest());
                return None;
            }
        };
        let travel = self.track() - self.thumb();
        if travel > 0.0 {
            self.at = ((y - grab) / travel).clamp(0.0, 1.0) * self.furthest();
        }
        Some(grab)
    }

    pub fn view(&self, grab: Option<f64>) -> Value {
        json!({
            "visible": self.content > self.container,
            "at": self.at.clamp(0.0, self.furthest()),
            "thumb": self.thumb(),
            "offset": self.offset(),
            "percent": (self.fraction() * 100.0).round(),
            "grab": grab,
        })
    }
}
