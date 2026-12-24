use super::arrow::sprung;

const DEVICE_FLAGS: [(u16, u64); 9] = [
    (59, 0x1),
    (56, 0x2),
    (60, 0x4),
    (55, 0x8),
    (54, 0x10),
    (58, 0x20),
    (61, 0x40),
    (57, 0x1_0000),
    (63, 0x80_0000),
];
const SCANS: [(u32, u16); 42] = [
    (0x0f, 48), (0x10, 12), (0x11, 13), (0x12, 14), (0x13, 15), (0x14, 17),
    (0x15, 16), (0x16, 32), (0x17, 34), (0x18, 31), (0x19, 35), (0x1a, 33),
    (0x1b, 30), (0x2b, 42), (0x3a, 57), (0x1e, 0), (0x1f, 1), (0x20, 2),
    (0x21, 3), (0x22, 5), (0x23, 4), (0x24, 38), (0x25, 40), (0x26, 37),
    (0x27, 41), (0x28, 39), (0x1c, 36), (0x2a, 56), (0x2c, 6), (0x2d, 7),
    (0x2e, 8), (0x2f, 9), (0x30, 11), (0x31, 45), (0x32, 46), (0x33, 43),
    (0x34, 47), (0x35, 44), (0x36, 60), (0x1d, 59), (0x38, 55), (0x39, 49),
];
const EXTENDED_SCANS: [(u32, u16); 7] = [
    (0x1d, 61), (0x38, 54), (0x5b, 58), (0x4b, 123), (0x48, 126), (0x50, 125),
    (0x4d, 124),
];
const PRESSED_FILL: f64 = 0.55;
const HINT_FILL: f64 = 0.16;
const PRESS_RESPONSE: f64 = 0.3;
const RELEASE_RESPONSE: f64 = 0.5;
const OUTLINE_SPREAD: f64 = 1.0;
const HIDDEN_OUTLINE_SPREAD: f64 = 6.0;

const KEY_DAMPING: f64 = 0.7;

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Key {
    pub code: u16,
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

const fn key(code: u16, x: f64, y: f64, width: f64, height: f64) -> Key {
    Key { code, x, y, width, height }
}

pub const KEYS: [Key; 50] = [
    key(48, -221.0, -16.0, 40.0, 28.0),
    key(12, -181.5, -16.0, 29.0, 28.0),
    key(13, -147.5, -16.0, 29.0, 28.0),
    key(14, -113.5, -16.0, 29.0, 28.0),
    key(15, -79.5, -16.0, 29.0, 28.0),
    key(17, -45.5, -16.0, 29.0, 28.0),
    key(16, -11.5, -16.0, 29.0, 28.0),
    key(32, 22.5, -16.0, 29.0, 28.0),
    key(34, 56.5, -16.0, 29.0, 28.0),
    key(31, 90.5, -16.0, 29.0, 28.0),
    key(35, 124.5, -16.0, 29.0, 28.0),
    key(33, 158.5, -16.0, 29.0, 28.0),
    key(30, 192.5, -16.0, 29.0, 28.0),
    key(42, 226.5, -16.0, 29.0, 28.0),
    key(57, -217.0, 17.0, 48.0, 28.0),
    key(0, -173.5, 17.0, 29.0, 28.0),
    key(1, -139.5, 17.0, 29.0, 28.0),
    key(2, -105.5, 17.0, 29.0, 28.0),
    key(3, -71.5, 17.0, 29.0, 28.0),
    key(5, -37.5, 17.0, 29.0, 28.0),
    key(4, -3.5, 17.0, 29.0, 28.0),
    key(38, 30.5, 17.0, 29.0, 28.0),
    key(40, 64.5, 17.0, 29.0, 28.0),
    key(37, 98.5, 17.0, 29.0, 28.0),
    key(41, 132.5, 17.0, 29.0, 28.0),
    key(39, 166.5, 17.0, 29.0, 28.0),
    key(36, 213.5, 17.0, 55.0, 28.0),
    key(56, -210.0, 50.0, 62.0, 28.0),
    key(6, -159.5, 50.0, 29.0, 28.0),
    key(7, -125.5, 50.0, 29.0, 28.0),
    key(8, -91.5, 50.0, 29.0, 28.0),
    key(9, -57.5, 50.0, 29.0, 28.0),
    key(11, -23.5, 50.0, 29.0, 28.0),
    key(45, 10.5, 50.0, 29.0, 28.0),
    key(46, 44.5, 50.0, 29.0, 28.0),
    key(43, 78.5, 50.0, 29.0, 28.0),
    key(47, 112.5, 50.0, 29.0, 28.0),
    key(44, 146.5, 50.0, 29.0, 28.0),
    key(60, 203.5, 50.0, 75.0, 28.0),
    key(63, -226.5, 83.0, 29.0, 28.0),
    key(59, -192.5, 83.0, 29.0, 28.0),
    key(58, -158.5, 83.0, 29.0, 28.0),
    key(55, -120.5, 83.0, 37.0, 28.0),
    key(49, -17.0, 83.0, 160.0, 28.0),
    key(54, 86.5, 83.0, 37.0, 28.0),
    key(61, 124.5, 83.0, 29.0, 28.0),
    key(123, 158.5, 83.0, 29.0, 28.0),
    key(126, 192.5, 75.5, 29.0, 13.0),
    key(125, 192.5, 90.5, 29.0, 13.0),
    key(124, 226.5, 83.0, 29.0, 28.0),
];

pub fn modifier_down(code: u16, flags: u64) -> Option<bool> {
    let (_, mask) = DEVICE_FLAGS.into_iter().find(|(modifier, _)| *modifier == code)?;
    Some(flags & mask != 0)
}

pub fn code_of_scan(scan: u32, extended: bool) -> Option<u16> {
    let scans: &[(u32, u16)] = if extended { &EXTENDED_SCANS } else { &SCANS };
    scans.iter().find(|(known, _)| *known == scan).map(|(_, code)| *code)
}

pub fn moved(response: f64, elapsed: f64) -> f64 {
    sprung(response, KEY_DAMPING, elapsed)
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct KeyLook {
    pub fill: f64,
    pub outline: f64,
    pub spread: f64,
    pub response: f64,
}

pub fn look(hinted: bool, pressed: bool) -> KeyLook {
    let lit = hinted || pressed;
    KeyLook {
        fill: if pressed {
            PRESSED_FILL
        } else if hinted {
            HINT_FILL
        } else {
            0.0
        },
        outline: if lit { 1.0 } else { 0.0 },
        spread: if lit { OUTLINE_SPREAD } else { HIDDEN_OUTLINE_SPREAD },
        response: if pressed { PRESS_RESPONSE } else { RELEASE_RESPONSE },
    }
}

pub fn hint_shown(seconds: f64, reduce_motion: bool) -> bool {
    reduce_motion || (seconds.floor() / 2.0).fract() == 0.0
}
