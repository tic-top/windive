//! The multi-display layout, SVIEW and the cursor overlay rectangle.
//!
//! Frame sizes (768/2048 blocks, strip reservation, the inspect strip split)
//! live in `inspection` (`geometry::video_size`, `geometry::detail_size`,
//! `state::Inspection::target`); this module lays out the composite they size.
//! Ported from Swift `MultiDisplayLayout`,
//! `DisplayPointer`, `ExternalScreenEncoder.viewPayload` and
//! `RealtimeCursorCompositor.placement`, which follow the original Mac
//! Skydive (macOS baseline, `core/tests/fixtures/inspection`). All
//! math is `f64` with Swift's rounding: `round` is half away from zero, `floor`
//! rounds down, integer division truncates toward zero.
// `!(a >= b)` keeps Swift's guard semantics: NaN fails the guard.
#![allow(clippy::neg_cmp_op_on_partial_ord)]

/// Strip thickness of an ordinary frame, in video pixels.
pub const STRIP: i64 = 112;

pub mod api;

use crate::inspection::geometry::pixel;
pub use crate::inspection::geometry::{Rect, Size};
use crate::swift_math::{max, min};

// ---- Multi-display layout ----

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Layout {
    /// Composed frame.
    pub width: i64,
    pub height: i64,
    /// Active display area at the top left.
    pub active_width: i64,
    pub active_height: i64,
    pub strip: i64,
    /// 1 when the strip is below (portrait active display), 0 when right.
    pub bottom: i32,
    pub count: i32,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LayoutError {
    /// Sizes, fewer than two displays, or the active bounds are not in the list.
    Arrange = 1,
    /// The active edge is too short for one slot per display.
    NoRoom = 2,
    /// A display has an empty or non-finite rectangle.
    Display = 3,
}

/// Lays the active area out at the top left and one tile per display in list order. Tiles fill
/// slots of `min(strip, edge / count)` from the top or left; the rest of the strip stays empty.
pub fn layout(
    active_width: i64,
    active_height: i64,
    active_bounds: Rect,
    displays: &[Rect],
    strip: i64,
) -> Result<(Layout, Vec<Rect>), LayoutError> {
    let bottom = active_bounds.height > active_bounds.width;
    let (extra_width, extra_height) = if bottom { (0, strip) } else { (strip, 0) };
    if active_width <= 0
        || active_height <= 0
        || strip <= 0
        || active_width > i64::MAX - extra_width
        || active_height > i64::MAX - extra_height
        || displays.len() < 2
        || displays.len() > i32::MAX as usize
        || !displays.contains(&active_bounds)
    {
        return Err(LayoutError::Arrange);
    }
    let slot = strip.min((if bottom { active_width } else { active_height }) / displays.len() as i64);
    if slot <= 0 {
        return Err(LayoutError::NoRoom);
    }
    let thickness = strip as f64;
    let gap = min((thickness * 12.0 / STRIP as f64).round(), (slot / 8) as f64);
    let edge = max(1.0, slot as f64 - gap);
    let mut tiles = Vec::with_capacity(displays.len());
    for (index, bounds) in displays.iter().enumerate() {
        if !(bounds.width > 0.0) || !(bounds.height > 0.0) || !bounds.finite() {
            return Err(LayoutError::Display);
        }
        let scale = edge / max(max(1.0, bounds.width), bounds.height);
        let tile_width = max(1.0, (bounds.width * scale).round());
        let tile_height = max(1.0, (bounds.height * scale).round());
        let along = (index as f64 + 0.5) * slot as f64;
        let center_x = if bottom { along } else { active_width as f64 + thickness / 2.0 };
        let center_y = if bottom { active_height as f64 + thickness / 2.0 } else { along };
        tiles.push(Rect::new(
            (center_x - tile_width / 2.0).round(),
            (center_y - tile_height / 2.0).round(),
            tile_width,
            tile_height,
        ));
    }
    let layout = Layout {
        width: active_width + extra_width,
        height: active_height + extra_height,
        active_width,
        active_height,
        strip,
        bottom: bottom as i32,
        count: displays.len() as i32,
    };
    Ok((layout, tiles))
}

pub const MISSING: f64 = 0.45;

pub fn outline(tile: Rect) -> f64 {
    let width = (min(tile.width, tile.height) * 0.125).floor();
    if !(width < 3.0) {
        3.0
    } else if width > 0.0 {
        width
    } else {
        0.0
    }
}

pub fn fit(tile: Rect, width: f64, height: f64) -> Rect {
    let scale = min(tile.width / width, tile.height / height);
    let (width, height) = (width * scale, height * scale);
    Rect::new(tile.x + tile.width / 2.0 - width * 0.5, tile.y + tile.height / 2.0 - height * 0.5, width, height)
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Hit {
    Desktop,
    Thumbnail(usize),
    Invalid,
}

impl Hit {
    pub fn code(self) -> i32 {
        match self {
            Hit::Desktop => -1,
            Hit::Thumbnail(index) => index as i32,
            Hit::Invalid => -2,
        }
    }
}

/// Composite pixel → active area, the first tile containing the pixel centre, or nothing (gaps,
/// the rest of the strip, outside the frame).
pub fn hit(layout: &Layout, tiles: &[Rect], x: i64, y: i64) -> Hit {
    if !(0..layout.width).contains(&x) || !(0..layout.height).contains(&y) {
        return Hit::Invalid;
    }
    if x < layout.active_width && y < layout.active_height {
        return Hit::Desktop;
    }
    let (column, row) = (x as f64 + 0.5, y as f64 + 0.5);
    tiles.iter().position(|tile| tile.contains(column, row)).map_or(Hit::Invalid, Hit::Thumbnail)
}

/// A pixel in a tile of the inspect (detail) frame → the same spot of that display's tile in the
/// ordinary frame. `None` when the point is not on a tile or misses it after scaling.
pub fn remap(
    detail: &Layout,
    detail_tiles: &[Rect],
    video: &Layout,
    video_tiles: &[Rect],
    x: i64,
    y: i64,
) -> Option<(i64, i64)> {
    let Hit::Thumbnail(index) = hit(detail, detail_tiles, x, y) else { return None };
    let (source, destination) = (detail_tiles.get(index)?, video_tiles.get(index)?);
    let offset_x = pixel(x as f64 - source.x, source.width, destination.width);
    let offset_y = pixel(y as f64 - source.y, source.height, destination.height);
    let (column, row) = ((destination.x + offset_x) as i64, (destination.y + offset_y) as i64);
    (hit(video, video_tiles, column, row) == Hit::Thumbnail(index)).then_some((column, row))
}

/// `DesktopCapture.DisplaySnapshot`: one-based display numbers in list order. `cursor == 0` when
/// the pointer is unknown or on no display; then `x` and `y` are 0.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct View {
    pub view: i32,
    pub cursor: i32,
    pub x: i32,
    pub y: i32,
}

/// `None` when the active index is not a display number 1...255.
pub fn view(displays: &[Rect], active: usize, pointer: Option<(f64, f64)>) -> Option<View> {
    if active >= displays.len() || active >= u8::MAX as usize {
        return None;
    }
    let mut snapshot = View { view: active as i32 + 1, ..View::default() };
    let Some((px, py)) = pointer.filter(|(x, y)| x.is_finite() && y.is_finite()) else { return Some(snapshot) };
    let Some(index) = displays.iter().position(|bounds| bounds.contains(px, py)).filter(|i| *i < u8::MAX as usize)
    else {
        return Some(snapshot);
    };
    let bounds = displays[index];
    let coordinate = |value: f64, lower: f64, upper: f64| {
        let (first, last) = (lower.ceil(), upper.ceil() - 1.0);
        if !(first <= last) {
            return None;
        }
        let point = min(last, max(first, value.round()));
        (point >= i32::MIN as f64 && point <= i32::MAX as f64).then_some(point as i32)
    };
    let (Some(x), Some(y)) = (coordinate(px, bounds.x, bounds.max_x()), coordinate(py, bounds.y, bounds.max_y()))
    else {
        return Some(snapshot);
    };
    snapshot.cursor = index as i32 + 1;
    snapshot.x = x;
    snapshot.y = y;
    Some(snapshot)
}

/// The 10-byte `SVIEW` v1 payload: view, cursor, big-endian `x` and `y`. A missing or out-of-range
/// cursor or coordinate zeroes the last nine bytes; `None` when `view` is not in 1...255.
pub fn view_payload(view: i64, cursor: Option<i64>, x: Option<i64>, y: Option<i64>) -> Option<[u8; 10]> {
    let view = u8::try_from(view).ok().filter(|view| *view > 0)?;
    let mut payload = [0u8; 10];
    payload[0] = view;
    let cursor = cursor.and_then(|value| u8::try_from(value).ok()).filter(|value| *value > 0);
    let x = x.and_then(|value| i32::try_from(value).ok());
    let y = y.and_then(|value| i32::try_from(value).ok());
    if let (Some(cursor), Some(x), Some(y)) = (cursor, x, y) {
        payload[1] = cursor;
        payload[2..6].copy_from_slice(&x.to_be_bytes());
        payload[6..10].copy_from_slice(&y.to_be_bytes());
    }
    Some(payload)
}

impl View {
    pub fn payload(&self) -> Option<[u8; 10]> {
        let cursor = (self.cursor > 0).then_some(self.cursor as i64);
        view_payload(self.view as i64, cursor, cursor.map(|_| self.x as i64), cursor.map(|_| self.y as i64))
    }
}

// ---- Thumbnail preview and display switching (Swift `DisplayPointer`) ----

pub const COMMAND_OTHER: i32 = 0;
pub const COMMAND_MOVE: i32 = 1;
pub const COMMAND_LEFT_CLICK: i32 = 2;
pub const COMMAND_PASS: i32 = 3;

/// The pending thumbnail preview: `active` 1 after a move onto a tile, with that ordinary-frame
/// point. A left click while it is set switches to the tile's display.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Preview {
    pub active: i32,
    pub tile: i32,
    pub x: i64,
    pub y: i64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Command {
    /// `computer.move` with the resolved target.
    Move {
        x: i64,
        y: i64,
        absolute: bool,
    },
    /// `computer.click` with no button or `left`.
    LeftClick,
    /// `computer.sleep`, `computer.wait`, `computer.release`.
    Pass,
    Other,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Route {
    Input,
    Preview,
    Select(usize),
    Unsupported,
}

impl Route {
    pub fn code(self) -> i32 {
        match self {
            Route::Unsupported => -1,
            Route::Input => 0,
            Route::Preview => 1,
            Route::Select(_) => 2,
        }
    }
}

/// Where a command goes in a composed frame. A move onto a tile previews it (not while holding);
/// moving back needs two absolute axes; only a left click (or a wait/release) may follow a preview.
pub fn route(layout: Option<(&Layout, &[Rect])>, preview: &mut Preview, command: Command, holding: bool) -> Route {
    let Some((layout, tiles)) = layout else {
        *preview = Preview::default();
        return Route::Input;
    };
    if let Command::Move { x, y, absolute } = command {
        return match hit(layout, tiles, x, y) {
            Hit::Desktop => {
                if preview.active != 0 && !absolute {
                    return Route::Unsupported;
                }
                *preview = Preview::default();
                Route::Input
            }
            Hit::Thumbnail(_) if holding => Route::Unsupported,
            Hit::Thumbnail(tile) => {
                *preview = Preview { active: 1, tile: tile as i32, x, y };
                Route::Preview
            }
            Hit::Invalid => Route::Unsupported,
        };
    }
    if preview.active == 0 || command == Command::Pass {
        return Route::Input;
    }
    let tile = preview.tile as usize;
    if holding || command != Command::LeftClick || hit(layout, tiles, preview.x, preview.y) != Hit::Thumbnail(tile) {
        return Route::Unsupported;
    }
    *preview = Preview::default();
    Route::Select(tile)
}

// ---- Composited cursor ----

/// the arrow rectangle in video pixels for a pointer in global desktop
/// coordinates on a display with `bounds`. `arrow` and `hotspot` are in desktop units, the hotspot
/// measured from the image's top left. The origin is the bottom left (Core Image) or, with
/// `top_left`, the top left with the same rounding. `None` when the pointer is off the display.
pub fn cursor_rect(
    pointer: (f64, f64),
    bounds: Rect,
    frame: Size,
    arrow: Size,
    hotspot: (f64, f64),
    top_left: bool,
) -> Option<Rect> {
    let (px, py) = pointer;
    if !px.is_finite() || !py.is_finite() || !(bounds.width > 0.0) || !(bounds.height > 0.0) || !bounds.finite() {
        return None;
    }
    if !bounds.contains(px, py) {
        return None;
    }
    let scale_x = frame.width / bounds.width;
    let scale_y = frame.height / bounds.height;
    let height = arrow.height * scale_y;
    let left = ((px - bounds.x - hotspot.0) * scale_x).round();
    let bottom = ((bounds.max_y() - py + hotspot.1) * scale_y - height).round();
    let y = if top_left { frame.height - bottom - height } else { bottom };
    Some(Rect::new(left, y, arrow.width * scale_x, height))
}

#[cfg(test)]
mod tests {
    use super::*;

    const A: Rect = Rect::new(-1440.0, -150.0, 1440.0, 900.0);
    const B: Rect = Rect::new(0.0, 0.0, 900.0, 1600.0);
    const C: Rect = Rect::new(900.0, 0.0, 1000.0, 1000.0);

    fn arrange(width: i64, height: i64, active: Rect, displays: &[Rect], strip: i64) -> (Layout, Vec<Rect>) {
        layout(width, height, active, displays, strip).unwrap()
    }

    fn r(x: f64, y: f64, w: f64, h: f64) -> Rect {
        Rect::new(x, y, w, h)
    }

    /// macOS baseline regression vectors and the Swift self test.
    #[test]
    fn layout_vectors() {
        let (ab_a, tiles) = arrange(640, 400, A, &[A, B], 112);
        assert_eq!((ab_a.width, ab_a.height, ab_a.bottom), (752, 400, 0));
        assert_eq!(tiles, [r(646.0, 25.0, 100.0, 63.0), r(668.0, 118.0, 56.0, 100.0)]);
        let (ab_b, tiles_b) = arrange(720, 1280, B, &[A, B], 112);
        assert_eq!((ab_b.width, ab_b.height, ab_b.bottom), (720, 1392, 1));
        assert_eq!(tiles_b, [r(6.0, 1305.0, 100.0, 63.0), r(140.0, 1286.0, 56.0, 100.0)]);
        let (abc_c, tiles) = arrange(640, 640, C, &[A, B, C], 112);
        assert_eq!((abc_c.width, abc_c.height), (752, 640));
        assert_eq!(tiles, [r(646.0, 25.0, 100.0, 63.0), r(668.0, 118.0, 56.0, 100.0), r(646.0, 230.0, 100.0, 100.0)]);
        let (abc_a, tiles) = arrange(300, 192, A, &[A, B, C], 112);
        assert_eq!((abc_a.width, abc_a.height), (412, 192));
        assert_eq!(tiles, [r(328.0, 15.0, 56.0, 35.0), r(340.0, 68.0, 32.0, 56.0), r(328.0, 132.0, 56.0, 56.0)]);
        let (detail, tiles) = arrange(640, 640, B, &[A, B], 168);
        assert_eq!((detail.width, detail.height, detail.strip), (640, 808, 168));
        assert_eq!(tiles, [r(9.0, 677.0, 150.0, 94.0), r(210.0, 649.0, 84.0, 150.0)]);

        assert_eq!(hit(&ab_b, &tiles_b, 719, 1279), Hit::Desktop);
        assert_eq!(hit(&ab_b, &tiles_b, 0, 1280), Hit::Invalid);
        assert_eq!(hit(&ab_b, &tiles_b, 6, 1305), Hit::Thumbnail(0));
        assert_eq!(hit(&ab_b, &tiles_b, 106, 1305), Hit::Invalid);
        assert_eq!(hit(&ab_b, &tiles_b, 140, 1286), Hit::Thumbnail(1));
        assert_eq!(hit(&ab_b, &tiles_b, i64::MAX, i64::MIN), Hit::Invalid);
        assert_eq!(hit(&ab_b, &tiles_b, -1, 0), Hit::Invalid);
    }

    #[test]
    fn layout_errors() {
        assert_eq!(layout(640, 400, A, &[A, A], 0), Err(LayoutError::Arrange));
        assert_eq!(layout(640, 400, A, &[A], 112), Err(LayoutError::Arrange));
        assert_eq!(layout(640, 400, C, &[A, B], 112), Err(LayoutError::Arrange));
        assert_eq!(layout(640, 400, A, &[A, B], i64::MAX), Err(LayoutError::Arrange));
        assert_eq!(layout(640, 1, A, &[A, B], 112), Err(LayoutError::NoRoom));
        assert_eq!(layout(640, 400, A, &[A, r(0.0, 0.0, 0.0, 10.0)], 112), Err(LayoutError::Display));
        assert_eq!(layout(640, 400, A, &[A, r(f64::NAN, 0.0, 10.0, 10.0)], 112), Err(LayoutError::Display));
    }

    #[test]
    fn views_and_payloads() {
        let ab = [A, B];
        let v = |active, pointer| view(&ab, active, pointer).unwrap();
        assert_eq!(v(1, Some((-0.2, 0.0))), View { view: 2, cursor: 1, x: -1, y: 0 });
        assert_eq!(v(0, Some((0.0, 0.0))), View { view: 1, cursor: 2, x: 0, y: 0 });
        assert_eq!(v(1, None), View { view: 2, ..View::default() });
        assert_eq!(v(1, Some((-123.5, -9.5))), View { view: 2, cursor: 1, x: -124, y: -10 });
        assert_eq!(v(1, Some((900.0, 0.0))), View { view: 2, ..View::default() });
        assert_eq!(v(1, Some((f64::NAN, 0.0))), View { view: 2, ..View::default() });
        let three = [A, B, C];
        assert_eq!(view(&three, 2, Some((1899.9, 999.9))).unwrap(), View { view: 3, cursor: 3, x: 1899, y: 999 });
        assert_eq!(view(&ab, 2, None), None);

        assert_eq!(v(1, Some((-0.2, 0.0))).payload().unwrap(), [2, 1, 0xff, 0xff, 0xff, 0xff, 0, 0, 0, 0]);
        assert_eq!(v(1, None).payload().unwrap(), [2, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        assert_eq!(
            view_payload(255, Some(255), Some(i32::MIN as i64), Some(i32::MAX as i64)).unwrap(),
            [255, 255, 128, 0, 0, 0, 127, 255, 255, 255]
        );
        assert_eq!(view_payload(0, Some(1), Some(0), Some(0)), None);
        assert_eq!(view_payload(256, Some(1), Some(0), Some(0)), None);
        for (cursor, x, y) in [
            (None, None, None),
            (None, Some(-1), Some(0)),
            (Some(0), Some(-1), Some(0)),
            (Some(256), Some(-1), Some(0)),
            (Some(1), None, Some(2)),
            (Some(1), Some(-1), None),
            (Some(1), Some(i32::MIN as i64 - 1), Some(2)),
            (Some(1), Some(-1), Some(i32::MAX as i64 + 1)),
        ] {
            assert_eq!(view_payload(2, cursor, x, y).unwrap(), [2, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        }
    }

    #[test]
    fn remap_and_route() {
        let displays = [A, B];
        let (video, video_tiles) = arrange(720, 1280, B, &displays, 112);
        let (detail, detail_tiles) = arrange(640, 640, B, &displays, 168);
        for (index, (source, destination)) in detail_tiles.iter().zip(&video_tiles).enumerate() {
            let first = remap(&detail, &detail_tiles, &video, &video_tiles, source.x as i64, source.y as i64);
            assert_eq!(first, Some((destination.x as i64, destination.y as i64)));
            let last = remap(
                &detail,
                &detail_tiles,
                &video,
                &video_tiles,
                source.max_x() as i64 - 1,
                source.max_y() as i64 - 1,
            );
            assert_eq!(last, Some((destination.max_x() as i64 - 1, destination.max_y() as i64 - 1)));
            assert_eq!(hit(&video, &video_tiles, last.unwrap().0, last.unwrap().1), Hit::Thumbnail(index));
            let after = remap(&detail, &detail_tiles, &video, &video_tiles, source.max_x() as i64, source.y as i64);
            assert_eq!(after, None);
        }
        assert_eq!(remap(&detail, &detail_tiles, &video, &video_tiles, 0, 0), None);

        let screen = Rect::new(0.0, 0.0, 640.0, 480.0);
        let (layout, tiles) = arrange(640, 480, screen, &[screen, Rect::new(-640.0, 0.0, 640.0, 480.0)], 112);
        let target = tiles[1];
        let (mx, my) = ((target.x + target.width / 2.0) as i64, (target.y + target.height / 2.0) as i64);
        let some = Some((&layout, tiles.as_slice()));
        let mut preview = Preview::default();
        let mv = Command::Move { x: mx, y: my, absolute: true };
        assert_eq!(route(some, &mut preview, mv, true), Route::Unsupported);
        assert_eq!(route(some, &mut preview, mv, false), Route::Preview);
        assert_eq!(route(some, &mut preview, Command::Other, false), Route::Unsupported);
        assert_eq!(route(some, &mut preview, Command::Pass, false), Route::Input);
        assert_eq!(route(some, &mut preview, Command::Move { x: 1, y: 1, absolute: false }, false), Route::Unsupported);
        assert_eq!(route(some, &mut preview, Command::LeftClick, false), Route::Select(1));
        assert_eq!(route(some, &mut preview, Command::LeftClick, false), Route::Input);
        assert_eq!(route(some, &mut preview, Command::Move { x: 1, y: 1, absolute: false }, false), Route::Input);
        assert_eq!(
            route(some, &mut preview, Command::Move { x: 700, y: 479, absolute: true }, false),
            Route::Unsupported
        );
        route(some, &mut preview, mv, false);
        assert_eq!(route(None, &mut preview, Command::LeftClick, false), Route::Input);
        assert_eq!(preview, Preview::default());
    }

    /// `probeDisplays` (macOS) and Tests/WindowsInspection: ordinary sizes with the strip reserved,
    /// then the inspect size and strip that `Inspection::target` derives from this layout.
    #[test]
    fn composite_sizes() {
        use crate::inspection::geometry::{blocks, video_size};
        use crate::inspection::state::{Composite, Frame, Inspect, Inspection};
        for (width, height, density, live_width, live_height) in [
            (510.0, 280.0, 1.0, 510.0, 280.0),
            (512.0, 288.0, 1.0, 432.0, 244.0),
            (1280.0, 1200.0, 2.0, 848.0, 796.0),
            (2560.0, 1440.0, 2.0, 1072.0, 604.0),
            (3840.0, 2160.0, 1.0, 1104.0, 622.0),
        ] {
            for portrait in [false, true] {
                let size = |h: f64, v: f64| if portrait { Size::new(v, h) } else { Size::new(h, v) };
                let live = video_size(size(width, height), size(width * density, height * density), 112.0);
                assert_eq!(live, Some(size(live_width, live_height)));
                assert!(blocks(live.unwrap(), size(112.0, 0.0)) <= 768);
            }
        }
        let displays = [A, B, Rect::new(900.0, 0.0, 1440.0, 1440.0), Rect::new(2340.0, 0.0, 1024.0, 1024.0)];
        for (index, width, height, detail_width, detail_height, strip) in [
            (0, 944, 590, 1126.0, 704.0, 134),
            (1, 532, 944, 704.0, 1252.0, 148),
            (2, 816, 816, 1126.0, 1126.0, 154),
            (3, 816, 816, 800.0, 800.0, 110),
        ] {
            let bounds = displays[index];
            let points = Size::new(bounds.width, bounds.height);
            let native = Size::new(bounds.width * 2.0, bounds.height * 2.0);
            assert_eq!(video_size(points, native, 112.0), Some(Size::new(width as f64, height as f64)));
            let (video, _) = arrange(width, height, bounds, &displays, 112);
            let mut inspection = Inspection::new();
            inspection.record_video(1);
            let frame = Frame { width, height, bounds: Rect::new(0.0, 0.0, points.width, points.height) };
            let command = Inspect {
                id: "i".into(),
                kind: "computer.inspect".into(),
                field_count: 1,
                capture: Some(1),
                invalid_capture: false,
            };
            let composite = Composite { width: video.width, height: video.height, strip: video.strip };
            assert_eq!(inspection.begin(&command, frame, None, Some((composite, true)), 0.0), Ok(true));
            let target = inspection.target(native).map(|target| (target.size, target.strip));
            if detail_width > width as f64 {
                assert_eq!(target, Some((Size::new(detail_width, detail_height), strip)));
            } else {
                // 800×800 after the strip is no larger than the video: nothing to inspect.
                assert_eq!(target, None);
                assert_eq!(inspection.take_outcomes()[0].code, Some("no_more_detail"));
            }
        }
    }

    #[test]
    fn cursor_rects() {
        let bounds = Rect::new(-100.0, 50.0, 200.0, 100.0);
        let frame = Size::new(400.0, 300.0);
        let arrow = Size::new(17.0, 23.0);
        let hotspot = (4.0, 4.0);
        // sx = 2, sy = 3: left = round((10 + 100 - 4) * 2), bottom = round((150 - 60 + 4) * 3 - 69).
        let rect = cursor_rect((10.0, 60.0), bounds, frame, arrow, hotspot, false).unwrap();
        assert_eq!(rect, Rect::new(212.0, 213.0, 34.0, 69.0));
        let top = cursor_rect((10.0, 60.0), bounds, frame, arrow, hotspot, true).unwrap();
        assert_eq!(top, Rect::new(212.0, 18.0, 34.0, 69.0));
        // Half pixels round away from zero, negative too.
        let half = cursor_rect((-100.0, 50.0), bounds, Size::new(100.0, 50.0), arrow, (1.0, 0.0), false).unwrap();
        assert_eq!(half.x, -1.0);
        assert_eq!(cursor_rect((100.0, 60.0), bounds, frame, arrow, hotspot, false), None);
        assert_eq!(cursor_rect((f64::NAN, 60.0), bounds, frame, arrow, hotspot, false), None);
    }
}
