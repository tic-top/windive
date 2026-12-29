pub const LOOP: f64 = 6.0;
const STOP: (f64, f64, f64) = (-64.0, 0.0, 44.0);
const ESC: (f64, f64, f64, f64) = (64.0, 0.0, 58.0, 40.0);
const POINTER_START: (f64, f64) = (-150.0, 72.0);
const APPEAR: (f64, f64) = (0.0, 0.3);
const GLIDE: (f64, f64) = (0.3, 1.3);
const CLICK: (f64, f64) = (1.5, 1.7);
const LEAVE: (f64, f64) = (2.4, 2.7);
const ESC_HINT: (f64, f64) = (2.7, 4.2);
const ESC_PRESSES: [(f64, f64); 2] = [(3.2, 3.35), (3.55, 3.7)];

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Stopping {
    pub stop_x: f64,
    pub stop_y: f64,
    pub stop_diameter: f64,
    pub esc_x: f64,
    pub esc_y: f64,
    pub esc_width: f64,
    pub esc_height: f64,
    pub pointer_x: f64,
    pub pointer_y: f64,
    pub pointer_opacity: f64,
    pub stop_pressed: bool,
    pub esc_pressed: bool,
    pub esc_hinted: bool,
}

fn within(time: f64, (start, end): (f64, f64)) -> bool {
    (start..end).contains(&time)
}

fn progress(time: f64, (start, end): (f64, f64)) -> f64 {
    (time - start) / (end - start)
}

pub fn stopping(seconds: f64, reduce_motion: bool) -> Stopping {
    let time = if reduce_motion || !seconds.is_finite() { CLICK.0 } else { seconds.rem_euclid(LOOP) };
    let glide = crate::cursor::smooth(progress(time, GLIDE));
    let opacity = if reduce_motion { 1.0 } else { crate::cursor::unit(progress(time, APPEAR)) * (1.0 - crate::cursor::unit(progress(time, LEAVE))) };
    Stopping {
        stop_x: STOP.0,
        stop_y: STOP.1,
        stop_diameter: STOP.2,
        esc_x: ESC.0,
        esc_y: ESC.1,
        esc_width: ESC.2,
        esc_height: ESC.3,
        pointer_x: super::mix(POINTER_START.0, STOP.0, glide),
        pointer_y: super::mix(POINTER_START.1, STOP.1, glide),
        pointer_opacity: opacity,
        stop_pressed: !reduce_motion && within(time, CLICK),
        esc_pressed: !reduce_motion && ESC_PRESSES.iter().any(|press| within(time, *press)),
        esc_hinted: reduce_motion || within(time, ESC_HINT),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_pointer_clicks_stop_then_esc_is_pressed_twice_and_it_loops() {
        let start = stopping(0.0, false);
        assert_eq!((start.pointer_x, start.pointer_y, start.pointer_opacity), (POINTER_START.0, POINTER_START.1, 0.0));
        let clicking = stopping(1.6, false);
        assert_eq!((clicking.pointer_x, clicking.pointer_y, clicking.pointer_opacity), (STOP.0, STOP.1, 1.0));
        assert!(clicking.stop_pressed && !clicking.esc_pressed);
        let presses: Vec<bool> = (0..60).map(|tick| stopping(2.7 + f64::from(tick) * 0.025, false).esc_pressed).collect();
        let starts = presses.windows(2).filter(|pair| !pair[0] && pair[1]).count();
        assert_eq!(starts, 2);
        assert_eq!(stopping(1.6 + LOOP, false), clicking);
        assert_eq!(stopping(5.9, false).pointer_opacity, 0.0);
    }

    #[test]
    fn reduced_motion_holds_one_still_frame() {
        let still = stopping(0.0, true);
        assert_eq!((still.pointer_x, still.pointer_opacity, still.stop_pressed, still.esc_pressed, still.esc_hinted),
                   (STOP.0, 1.0, false, false, true));
        for seconds in [0.4, 1.6, 3.3, 5.0, 123.4] {
            assert_eq!(stopping(seconds, true), still);
        }
    }
}
