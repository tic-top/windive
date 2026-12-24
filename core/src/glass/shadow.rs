#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Shadow {
    pub opacity: f64,
    pub blur: f64,
    pub drop: f64,
}

const BAR: Shadow = Shadow { opacity: 0.12, blur: 10.0, drop: 3.0 };
const BLOSSOM: Shadow = Shadow { opacity: 0.1203, blur: 16.0, drop: 2.0 };
const REACH: f64 = 3.0;
const TERMS: [f64; 5] = [0.254_829_592, -0.284_496_736, 1.421_413_741, -1.453_152_027, 1.061_405_429];
const SLOPE: f64 = 0.327_591_1;

pub fn shadow(petals: f64) -> Shadow {
    if petals > 0.0 { BLOSSOM } else { BAR }
}

pub fn reach(shadow: Shadow) -> f64 {
    (shadow.blur * REACH + shadow.drop).ceil()
}

fn covered(distance: f64, blur: f64) -> f64 {
    let scaled = distance / (blur * std::f64::consts::SQRT_2);
    let part = 1.0 / (1.0 + SLOPE * scaled.abs());
    let tail = part * TERMS.iter().rev().fold(0.0, |sum, term| sum * part + term) * (-scaled * scaled).exp();
    if scaled < 0.0 { tail / 2.0 } else { 1.0 - tail / 2.0 }
}

pub fn strength(shadow: Shadow, width: f64, height: f64, x: f64, y: f64) -> f64 {
    let inside = |place: f64, length: f64| covered(place, shadow.blur) - covered(place - length, shadow.blur);
    shadow.opacity * (inside(x, width) * inside(y - shadow.drop, height)).clamp(0.0, 1.0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_shadow_is_darkest_under_the_middle_and_gone_at_its_reach() {
        let bar = shadow(0.0);
        let at = |x, y| strength(bar, 240.0, 36.0, x, y);
        assert!(at(120.0, 21.0) > at(120.0, 36.0) && at(120.0, 36.0) > at(120.0, 0.0));
        assert!((at(120.0, 21.0) - 0.12 * 0.928).abs() < 0.001);
        assert!(at(120.0, 36.0 + reach(bar)) < 0.0005 && at(-reach(bar), 18.0) < 0.0005);
        assert_eq!(reach(bar), 33.0);
    }

    #[test]
    fn the_blossom_casts_a_wider_shadow_than_the_bar() {
        assert_eq!(shadow(0.0), Shadow { opacity: 0.12, blur: 10.0, drop: 3.0 });
        assert_eq!(shadow(0.01), Shadow { opacity: 0.1203, blur: 16.0, drop: 2.0 });
    }
}
