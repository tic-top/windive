use super::{motion, pacing};

pub const TOOLS: [&str; 11] =
    ["pen", "pen2", "pen3", "pen4", "pen5", "pen6", "pen7", "eraser", "selection", "bg", "text1"];
pub const SMOOTHINGS: std::ops::RangeInclusive<f64> = 0.0..=1.0;
pub use pacing::SPEEDS;

#[derive(Clone, Debug)]
pub struct Tuning {
    pub speed: f64,
    pub smoothing: f64,
    pub tools: Vec<&'static str>,
}

impl Default for Tuning {
    fn default() -> Self {
        Tuning { speed: pacing::SPEED, smoothing: motion::SMOOTHING, tools: TOOLS.to_vec() }
    }
}

impl Tuning {
    pub fn set(&mut self, speed: Option<f64>, smoothing: Option<f64>) {
        self.speed = speed.unwrap_or(self.speed).clamp(*SPEEDS.start(), *SPEEDS.end());
        self.smoothing = smoothing.unwrap_or(self.smoothing).clamp(*SMOOTHINGS.start(), *SMOOTHINGS.end());
    }

    pub fn enable(&mut self, names: &[&str]) -> bool {
        let tools: Vec<_> = TOOLS.into_iter().filter(|tool| names.contains(tool)).collect();
        let changed = tools != self.tools;
        self.tools = tools;
        changed
    }

    pub fn lacks(&self, tool: &str) -> bool {
        TOOLS.contains(&tool) && !self.tools.contains(&tool)
    }

    pub fn note(&self) -> String {
        let titles: Vec<_> = self.tools.iter().map(|tool| title(tool)).collect();
        let list = if titles.is_empty() { "none".to_owned() } else { titles.join(", ") };
        format!("Enabled drawing tools: {list}. Only use enabled tools.")
    }
}

fn title(tool: &'static str) -> &'static str {
    if tool == "eraser" { "erase" } else { tool }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_model_is_told_which_tools_are_left() {
        let mut tuning = Tuning::default();
        assert!(!tuning.enable(&TOOLS));
        assert!(tuning.enable(&["text1", "eraser", "crayon", "pen"]));
        assert_eq!(tuning.note(), "Enabled drawing tools: pen, erase, text1. Only use enabled tools.");
        assert!(tuning.enable(&[]));
        assert_eq!(tuning.note(), "Enabled drawing tools: none. Only use enabled tools.");
    }
}
