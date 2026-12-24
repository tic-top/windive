#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Focus {
    pub focused: bool,
    pub anchor: Option<(f64, f64)>,
}

impl Focus {
    fn goal(&self) -> f64 {
        if self.focused { 1.0 } else { 0.0 }
    }

    pub fn progress(&self, artwork: f64) -> f64 {
        match self.anchor {
            None => artwork * self.goal(),
            Some((start, focus)) if artwork > start => {
                focus + (self.goal() - focus) * ((artwork - start) / (1.0 - start))
            }
            Some((start, focus)) => artwork * focus / start,
        }
    }

    pub fn set(&mut self, focused: bool, artwork: f64) {
        if focused == self.focused {
            return;
        }
        self.anchor = (artwork > 0.0 && artwork < 1.0).then(|| (artwork, self.progress(artwork)));
        self.focused = focused;
    }
}
