use super::anchor::{Anchor, Edge};
use super::{Bounds, Rect, Vector};

fn meets(one: Rect, other: Rect) -> bool {
    one.x < other.max_x() && other.x < one.max_x() && one.y < other.max_y() && other.y < one.max_y()
}

fn beyond(screen: Rect, edge: Edge, main_top: f64, listed: Rect) -> f64 {
    match edge {
        Edge::Bottom => (main_top - screen.y) - listed.max_y(),
        Edge::Left => listed.x - screen.x,
        Edge::Right => screen.max_x() - listed.max_x(),
    }
}

fn artwork(screen: Rect, edge: Edge, main_top: f64, tile: Rect, list: Option<Rect>) -> f64 {
    let Some(list) = list.filter(|list| list.width > 0.0 && list.height > 0.0 && meets(*list, tile)) else { return 0.0 };
    let gap = beyond(screen, edge, main_top, list);
    if gap > 0.0 { beyond(screen, edge, main_top, tile) + gap * -0.5 } else { 0.0 }
}

fn projected(screen: Rect, edge: Edge, from: Vector) -> Anchor {
    let point = match edge {
        Edge::Bottom => Vector { x: from.x, y: screen.y },
        Edge::Left => Vector { x: screen.x, y: from.y },
        Edge::Right => Vector { x: screen.max_x(), y: from.y },
    };
    Anchor::ScreenEdge { point, edge }
}

fn past(screen: Rect, edge: Edge, tile: Rect) -> Option<f64> {
    let middle = tile.middle();
    let (across, from, to) = match edge {
        Edge::Bottom => (middle.x, screen.x, screen.max_x()),
        Edge::Left | Edge::Right => (middle.y, screen.y, screen.max_y()),
    };
    let distance = match edge {
        Edge::Bottom => screen.y - tile.max_y(),
        Edge::Left => screen.x - tile.max_x(),
        Edge::Right => tile.x - screen.max_x(),
    };
    (from <= across && across < to && (0.0..=tile.side()).contains(&distance)).then_some(distance)
}

pub fn found(screens: &[Rect], tile: Rect, list: Option<Rect>, horizontal: bool) -> Option<Anchor> {
    if !tile.finite() || tile.width <= 0.0 || tile.height <= 0.0 {
        return None;
    }
    let main_top = screens.first()?.max_y();
    let shown = Rect { x: tile.x, y: main_top - tile.max_y(), width: tile.width, height: tile.height };
    let middle = shown.middle();
    if let Some(screen) = screens.iter().copied().find(|screen| screen.contains(middle.x, middle.y)) {
        let edge = match (horizontal, middle.x >= screen.middle().x) {
            (true, _) => Edge::Bottom,
            (false, true) => Edge::Right,
            (false, false) => Edge::Left,
        };
        return Some(Anchor::Tile { tile: shown, artwork: artwork(screen, edge, main_top, tile, list), edge });
    }
    let edges: &[Edge] = if horizontal { &[Edge::Bottom] } else { &[Edge::Left, Edge::Right] };
    let mut nearest: Option<(f64, Anchor)> = None;
    for screen in screens {
        for edge in edges {
            let Some(distance) = past(*screen, *edge, shown) else { continue };
            if nearest.is_none_or(|(least, _)| distance < least) {
                nearest = Some((distance, projected(*screen, *edge, middle)));
            }
        }
    }
    nearest.map(|(_, anchor)| anchor)
}

pub fn followed(screens: &[Rect], last: Anchor, tile: Option<Rect>) -> Option<Anchor> {
    let edge = match last {
        Anchor::Tile { edge, .. } | Anchor::ScreenEdge { edge, .. } => edge,
        Anchor::Button { .. } | Anchor::Materialize { .. } => return None,
    };
    let Some(tile) = tile else {
        let middle = last.plate()?.middle();
        return screens.iter().find(|screen| screen.contains(middle.x, middle.y)).map(|screen| projected(*screen, edge, middle));
    };
    let next = found(screens, tile, None, edge == Edge::Bottom)?;
    match (next, last) {
        (Anchor::Tile { tile, edge: now, .. }, Anchor::Tile { artwork, .. }) if now == edge => {
            Some(Anchor::Tile { tile, artwork, edge })
        }
        _ => Some(next),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SCREEN: Rect = Rect { x: 0.0, y: 0.0, width: 1440.0, height: 900.0 };

    #[test]
    fn a_tile_in_the_dock_is_a_tile_and_a_hidden_one_is_a_point_on_the_edge() {
        let tile = Rect { x: 700.0, y: 830.0, width: 60.0, height: 60.0 };
        let list = Rect { x: 200.0, y: 826.0, width: 1000.0, height: 68.0 };
        let anchor = found(&[SCREEN], tile, Some(list), true).unwrap();
        let shown = Rect { x: 700.0, y: 10.0, width: 60.0, height: 60.0 };
        assert_eq!(anchor, Anchor::Tile { tile: shown, artwork: 7.0, edge: Edge::Bottom });
        let hidden = Anchor::ScreenEdge { point: Vector { x: 730.0, y: 0.0 }, edge: Edge::Bottom };
        assert_eq!(followed(&[SCREEN], anchor, None), Some(hidden));
        assert_eq!(found(&[SCREEN], Rect { y: 905.0, ..tile }, None, true), Some(hidden));
        assert_eq!(followed(&[SCREEN], hidden, None), None);
    }
}
