use super::geometry::{Size, blocks, strip_size, video_size};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Scale {
    Division(u32),
    Edge(u32),
    Lines(u32),
}

const MAXIMUM_BLOCKS: i64 = 4096;
const MAXIMUM_SIDE: f64 = 8192.0;

impl Scale {
    pub const DEFAULT: Scale = Scale::Edge(1024);
    pub const ALL: [Scale; 14] = [
        Scale::Division(1),
        Scale::Division(2),
        Scale::Division(4),
        Scale::Division(8),
        Scale::Edge(256),
        Scale::Edge(512),
        Scale::Edge(1024),
        Scale::Edge(2048),
        Scale::Edge(4096),
        Scale::Edge(8192),
        Scale::Lines(2160),
        Scale::Lines(1080),
        Scale::Lines(720),
        Scale::Lines(480),
    ];

    pub fn id(self) -> String {
        match self {
            Scale::Division(value) => format!("division:{value}"),
            Scale::Edge(value) => format!("edge:{value}"),
            Scale::Lines(value) => format!("video:{value}"),
        }
    }

    pub fn parse(id: &str) -> Option<Scale> {
        Scale::ALL.into_iter().find(|scale| scale.id() == id)
    }

    pub fn title(self) -> String {
        match self {
            Scale::Division(1) => "Full".into(),
            Scale::Division(value) => format!("1/{value}"),
            Scale::Edge(value) => format!("{value} px"),
            Scale::Lines(2160) => "4K".into(),
            Scale::Lines(value) => format!("{value}p"),
        }
    }

    pub fn size(self, native: Size) -> Size {
        let ratio = match self {
            Scale::Division(value) => 1.0 / f64::from(value),
            Scale::Edge(value) => (f64::from(value) / native.width.max(native.height)).min(1.0),
            Scale::Lines(value) => (f64::from(value) / native.width.min(native.height)).min(1.0),
        };
        let even = |side: f64| ((side * ratio / 2.0).floor() * 2.0).max(2.0);
        Size::new(even(native.width), even(native.height))
    }

    pub fn available(self, native: Size) -> bool {
        self == Scale::DEFAULT
            || !matches!(self, Scale::Edge(value) if f64::from(value) > native.width.max(native.height))
                && encodable(self.size(native), Size::ZERO)
    }

    pub fn chosen(id: Option<&str>, native: Option<Size>) -> Scale {
        id.and_then(Scale::parse)
            .filter(|scale| native.is_none_or(|native| scale.available(native)))
            .unwrap_or(Scale::DEFAULT)
    }
}

fn encodable(size: Size, extra: Size) -> bool {
    size.width + extra.width + 31.0 < MAXIMUM_SIDE
        && size.height + extra.height + 31.0 < MAXIMUM_SIDE
        && blocks(size, extra) <= MAXIMUM_BLOCKS
}

pub fn scaled_video_size(points: Size, native: Size, strip: f64, id: Option<&str>) -> Option<Size> {
    let ordinary = video_size(points, native, strip)?;
    let scale = Scale::chosen(id, Some(native));
    if scale == Scale::DEFAULT {
        return Some(ordinary);
    }
    let extra = if points.height > points.width { Size::new(0.0, strip) } else { Size::new(strip, 0.0) };
    let base = scale.size(native);
    let size = if strip > 0.0 { strip_size(base, strip) } else { base };
    Some(if encodable(size, extra) { size } else { ordinary })
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::inspection::geometry::edge_size;

    const NATIVE: Size = Size::new(3024.0, 1964.0);
    const POINTS: Size = Size::new(1512.0, 982.0);

    #[test]
    fn default_scale_keeps_every_ordinary_size() {
        assert_eq!(Scale::DEFAULT.size(NATIVE), edge_size(NATIVE));
        for width in (200..6000).step_by(173) {
            for height in (200..4000).step_by(131) {
                let native = Size::new(f64::from(width), f64::from(height));
                for strip in [0.0, 112.0] {
                    for id in [None, Some("edge:1024"), Some("edge:9"), Some("half"), Some("")] {
                        assert_eq!(scaled_video_size(native, native, strip, id), video_size(native, native, strip));
                    }
                }
            }
        }
    }

    #[test]
    fn every_available_choice_stays_even_and_encodable() {
        for (width, height) in [(3024, 1964), (1920, 1080), (1080, 1920), (3840, 2160), (5120, 2880), (6016, 3384), (800, 600)] {
            let native = Size::new(f64::from(width), f64::from(height));
            for scale in Scale::ALL {
                assert_eq!(Scale::parse(&scale.id()), Some(scale));
                for strip in [0.0, 112.0] {
                    let size = scaled_video_size(native, native, strip, Some(&scale.id())).unwrap();
                    assert!(size.width % 2.0 == 0.0 && size.height % 2.0 == 0.0, "{scale:?} {size:?}");
                    assert!(size.width <= native.width && size.height <= native.height, "{scale:?} {size:?}");
                    assert!(blocks(size, Size::new(strip, 0.0)) <= MAXIMUM_BLOCKS, "{scale:?} {size:?}");
                }
            }
        }
        assert_eq!(scaled_video_size(POINTS, NATIVE, 0.0, Some("video:1080")), Some(Size::new(1662.0, 1080.0)));
        assert_eq!(scaled_video_size(POINTS, NATIVE, 0.0, Some("division:4")), Some(Size::new(756.0, 490.0)));
    }
}
