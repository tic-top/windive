use serde_json::{Map, Value, json};

use super::board::Palette;

const LUMINANCE: [f64; 3] = [0.2126, 0.7152, 0.0722];
const DARK_INK_ABOVE: f64 = 0.179;
const PANEL_ALPHA: f64 = 0.92;

fn linear(channel: f64) -> f64 {
    if channel <= 0.04045 { channel / 12.92 } else { ((channel + 0.055) / 1.055).powf(2.4) }
}

pub fn ink_on(background: [f64; 4]) -> [f64; 4] {
    let luminance: f64 = LUMINANCE.iter().zip(background).map(|(weight, channel)| weight * linear(channel)).sum();
    let ink = if luminance > DARK_INK_ABOVE { 0.0 } else { 1.0 };
    [ink, ink, ink, 1.0]
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Backing {
    Off,
    Automatic,
    Given([f64; 4]),
}

impl Backing {
    pub fn dress(self, label: &mut Map<String, Value>, named: bool, palette: &Palette) {
        let [r, g, b, _] = palette.window;
        let [red, green, blue, _] = palette.text;
        let (ink, fill) = match self {
            Backing::Off => (palette.text, None),
            Backing::Automatic => ([red, green, blue, 1.0], Some([r, g, b, PANEL_ALPHA])),
            Backing::Given(fill) => (ink_on(fill), Some(fill)),
        };
        if !named {
            label.insert("color".into(), json!(ink));
        }
        label.insert("background".into(), json!(fill));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn grey_turns_from_white_to_black_ink_at_118() {
        let ink = |level: u8| {
            let grey = f64::from(level) / 255.0;
            ink_on([grey, grey, grey, 1.0])
        };
        assert!((0..=117).all(|level| ink(level) == [1.0; 4]));
        assert!((118..=255).all(|level| ink(level) == [0.0, 0.0, 0.0, 1.0]));
    }
}
