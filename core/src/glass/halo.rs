use crate::motion::ease_curve;

pub const DURATION: f64 = 0.25;
const REST_WIDTH: f64 = 2.0;
const TRAVEL_WIDTH: f64 = 25.0;
const WIDTH_CURVE: [f64; 4] = [0.37, 0.0, 0.29, 0.86];
const OPACITY_CURVE: [f64; 4] = [0.52, 0.0, 1.0, 0.82];

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Halo {
    pub width: f64,
    pub opacity: f64,
    pub settled: bool,
}

pub fn halo(elapsed: f64) -> Halo {
    let progress = elapsed / DURATION;
    Halo {
        width: REST_WIDTH + TRAVEL_WIDTH * (1.0 - ease_curve(WIDTH_CURVE, progress)),
        opacity: ease_curve(OPACITY_CURVE, progress),
        settled: progress >= 1.0,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_halo_closes_in_on_the_edge_and_stays() {
        assert_eq!(halo(0.0), Halo { width: 27.0, opacity: 0.0, settled: false });
        assert_eq!(halo(-1.0), halo(0.0));
        assert_eq!(halo(0.25), Halo { width: 2.0, opacity: 1.0, settled: true });
        assert_eq!(halo(f64::INFINITY), halo(0.25));
        let steps: Vec<_> = (0..=25).map(|step| halo(f64::from(step) / 100.0)).collect();
        assert!(steps.windows(2).all(|pair| pair[1].width < pair[0].width && pair[1].opacity > pair[0].opacity));
    }
}
