use super::{Bounds, Rect, Vector};
use crate::swift_math;

pub const ORB: f64 = 56.0;
const EDGE_OUTSET: f64 = 72.0;
pub(crate) const TILE_MARGIN: f64 = 2.0;
const TILE_SHARE: f64 = 0.8046875;
const TILE_UNITS: f64 = 1.0 / 1024.0;
const TILE_BODY: f64 = 809.0;
const TILE_BLEED: f64 = 1.02;
const BEND_ROOM: f64 = 64.0;
const BUTTON_OUTSET: f64 = -0.5;

#[repr(u8)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Edge {
    Bottom = 0,
    Left = 1,
    Right = 2,
}

impl Edge {
    pub fn from_code(code: u8) -> Self {
        match code {
            1 => Self::Left,
            2 => Self::Right,
            _ => Self::Bottom,
        }
    }

    fn outward(self, from: Vector, by: f64) -> Vector {
        match self {
            Self::Bottom => Vector { x: from.x, y: from.y - by },
            Self::Left => Vector { x: from.x - by, y: from.y },
            Self::Right => Vector { x: from.x + by, y: from.y },
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Anchor {
    Tile { tile: Rect, artwork: f64, edge: Edge },
    ScreenEdge { point: Vector, edge: Edge },
    Button { center: Vector, diameter: f64 },
    Materialize { center: Vector },
}

pub fn artwork(tile: Rect) -> Rect {
    let side = tile.side();
    let side = if side >= 0.0 { side } else { 0.0 } * TILE_SHARE;
    let corner = tile.middle() - Vector { x: side * 0.5, y: side * 0.5 };
    let square = Rect { x: corner.x, y: corner.y, width: side, height: side };
    let body = side * TILE_BODY * TILE_UNITS * TILE_BLEED;
    let inset = side * 0.5 * TILE_UNITS * TILE_BLEED + body * 0.5;
    let origin = square.middle() - Vector { x: inset, y: inset };
    Rect { x: origin.x, y: origin.y, width: body, height: body }
}

impl Anchor {
    pub fn is_dock(self) -> bool {
        matches!(self, Self::Tile { .. } | Self::ScreenEdge { .. })
    }

    pub fn is_screen_edge(self) -> bool {
        matches!(self, Self::ScreenEdge { .. })
    }

    pub fn is_button(self) -> bool {
        matches!(self, Self::Button { .. })
    }

    pub fn plate(self) -> Option<Rect> {
        let Self::Tile { tile, artwork, edge } = self else { return None };
        Some(Rect::square(edge.outward(tile.middle(), artwork), tile.side()))
    }

    pub fn rect(self) -> Rect {
        match self {
            Self::Tile { .. } => artwork(self.plate().unwrap_or_default().inset(TILE_MARGIN)),
            Self::ScreenEdge { point, edge } => {
                let end = match edge {
                    Edge::Bottom => Vector { x: point.x, y: point.y + -EDGE_OUTSET },
                    Edge::Left => Vector { x: point.x + -EDGE_OUTSET, y: point.y },
                    Edge::Right => Vector { x: point.x + EDGE_OUTSET, y: point.y },
                };
                Rect { x: end.x, y: end.y, width: 0.0, height: 0.0 }
            }
            Self::Button { center, diameter } => {
                Rect { x: center.x, y: center.y, width: 0.0, height: 0.0 }.inset(diameter * BUTTON_OUTSET)
            }
            Self::Materialize { center } => Rect { x: center.x, y: center.y, width: 0.0, height: 0.0 },
        }
    }

    pub fn bend(self, resting: Rect, screen: Rect) -> f64 {
        let (from, to) = (resting.middle(), self.rect().middle());
        let across = from.x - to.x;
        if (from.y - to.y).abs() <= across.abs() {
            let side = if across >= 0.0 { 1.0 } else { -1.0 };
            return if from.y < screen.middle().y { side } else { -side };
        }
        let side = if from.y - to.y > 0.0 { -1.0 } else { 1.0 };
        if resting.x - screen.x < BEND_ROOM {
            return side;
        }
        if screen.max_x() - resting.max_x() < BEND_ROOM {
            return -side;
        }
        match self {
            Self::Tile { edge: Edge::Left, .. } | Self::ScreenEdge { edge: Edge::Left, .. } => side,
            Self::Tile { edge: Edge::Right, .. } | Self::ScreenEdge { edge: Edge::Right, .. } => -side,
            _ if across <= 0.0 => 1.0,
            _ => -1.0,
        }
    }

    pub fn span(self, resting: Rect) -> Vector {
        resting.middle() - self.rect().middle()
    }
}

pub fn room(resting: Rect, shown: Rect, screen: Rect, width: f64) -> (f64, f64) {
    const MARGIN: f64 = 12.0;
    let middle = resting.middle().x;
    let wide = if width <= resting.width { resting.width } else { width };
    let left = if middle - screen.x < resting.width { wide } else { width };
    let right = if screen.max_x() - middle < resting.width { wide } else { width };
    let center = shown.middle().x;
    let least = left * 0.5 + screen.x + MARGIN;
    let most = screen.max_x() - right * 0.5 + -MARGIN;
    (swift_math::min(center, least), if center <= most { most } else { center })
}
