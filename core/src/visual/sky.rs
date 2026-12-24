use super::mix;
use crate::motion::ease_smoothstep;

pub const STOPS: usize = 6;
pub const GLOWS: usize = 4;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkyStop {
    pub location: f64,
    pub red: f64,
    pub green: f64,
    pub blue: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct SkyGlow {
    pub red: f64,
    pub green: f64,
    pub blue: f64,
    pub opacity: f64,
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
    pub shear: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Sky {
    pub stops: [SkyStop; STOPS],
    pub glows: [SkyGlow; GLOWS],
}

const fn channel(color: u32, shift: u32) -> f64 {
    ((color >> shift) & 0xff) as f64 / 255.0
}

const fn stop(location: f64, color: u32) -> SkyStop {
    SkyStop { location, red: channel(color, 16), green: channel(color, 8), blue: channel(color, 0) }
}

const fn glow(color: u32, opacity: f64, [x, y]: [f64; 2], [width, height]: [f64; 2], shear: f64) -> SkyGlow {
    let SkyStop { red, green, blue, .. } = stop(0.0, color);
    SkyGlow { red, green, blue, opacity, x, y, width, height, shear }
}

const PALETTES: [Sky; 3] = [
    Sky {
        stops: [
            stop(0.0, 0x0a1034),
            stop(0.3, 0x182355),
            stop(0.57, 0x383c78),
            stop(0.78, 0x69538c),
            stop(0.92, 0xa86f95),
            stop(1.0, 0xd99695),
        ],
        glows: [
            glow(0x4c53a6, 0.53, [-36.0, 319.95], [564.0, 244.9], 29.76),
            glow(0x9065af, 0.23, [372.0, 264.65], [486.0, 181.7], -22.08),
            glow(0x1849b0, 0.0, [324.0, 120.0], [540.0, 165.9], 30.24),
            glow(0xffca93, 0.8, [510.0, 434.5], [588.0, 134.3], -14.28),
        ],
    },
    Sky {
        stops: [
            stop(0.0, 0x233876),
            stop(0.25, 0x505b9e),
            stop(0.48, 0x9484c2),
            stop(0.71, 0xdaa5c3),
            stop(0.88, 0xf9b8aa),
            stop(1.0, 0xffdaaf),
        ],
        glows: [
            glow(0x9186db, 0.55, [-48.0, 205.0], [528.0, 249.0], -23.0),
            glow(0xffaca4, 0.35, [186.0, 423.0], [426.0, 158.0], 29.0),
            glow(0x1849b0, 0.0, [324.0, 120.0], [540.0, 165.9], 30.24),
            glow(0xffe3af, 0.84, [528.0, 356.0], [666.0, 242.0], 29.0),
        ],
    },
    Sky {
        stops: [
            stop(0.0, 0x040e35),
            stop(0.19, 0x0c225f),
            stop(0.44, 0x1d50a9),
            stop(0.64, 0x2f83d8),
            stop(0.81, 0x67c0eb),
            stop(1.0, 0xc7ebf7),
        ],
        glows: [
            glow(0x8bd6fa, 0.65, [-36.0, 280.45], [468.0, 213.3], -32.4),
            glow(0x8dedee, 0.58, [564.0, 359.45], [510.0, 193.55], -32.34),
            glow(0x1849b0, 0.47, [324.0, 201.45], [540.0, 165.9], 30.24),
            glow(0xfff0d7, 0.56, [54.0, 434.5], [510.0, 158.0], -26.4),
        ],
    },
];

pub fn sky(progress: f64) -> Sky {
    let last = PALETTES.len() - 1;
    let place = if progress.is_nan() { 0.0 } else { progress.clamp(0.0, 1.0) } * last as f64;
    let (from, to) = (&PALETTES[place.floor() as usize], &PALETTES[place.ceil() as usize]);
    let part = place - place.floor();
    Sky {
        stops: std::array::from_fn(|index| {
            let (from, to) = (from.stops[index], to.stops[index]);
            SkyStop {
                location: mix(from.location, to.location, part),
                red: mix(from.red, to.red, part),
                green: mix(from.green, to.green, part),
                blue: mix(from.blue, to.blue, part),
            }
        }),
        glows: std::array::from_fn(|index| {
            let (from, to) = (from.glows[index], to.glows[index]);
            SkyGlow {
                red: mix(from.red, to.red, part),
                green: mix(from.green, to.green, part),
                blue: mix(from.blue, to.blue, part),
                opacity: mix(from.opacity, to.opacity, part),
                x: mix(from.x, to.x, part),
                y: mix(from.y, to.y, part),
                width: mix(from.width, to.width, part),
                height: mix(from.height, to.height, part),
                shear: mix(from.shear, to.shear, part),
            }
        }),
    }
}

pub fn glow_strength(distance: f64) -> f64 {
    1.0 - ease_smoothstep(distance.clamp(0.0, 1.0))
}
