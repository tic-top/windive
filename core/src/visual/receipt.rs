const HEAD: f64 = 294.0;
const ITEM: f64 = 44.0;
const TUCK: f64 = 100.0;
const TUCK_REACH: f64 = 135.0;
const PLEAT: f64 = 22.0;
const SHADE: f64 = 0.22;
pub const TOP_INSET: f64 = 44.0;
pub const BOTTOM_INSET: f64 = 24.0;

pub fn longest(items: u32) -> f64 {
    f64::from(items) * ITEM + HEAD
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Layout {
    pub height: f64,
    pub top: f64,
    pub remaining: f64,
}

pub fn layout(content: f64, offset: f64, visible: f64) -> Layout {
    Layout {
        height: content - TOP_INSET - BOTTOM_INSET,
        top: TOP_INSET - offset,
        remaining: content - (offset + visible),
    }
}

pub fn folded(remaining: f64, longest: f64, before: f64) -> f64 {
    let hidden = if remaining >= 0.0 { remaining } else { 0.0 };
    let length = hidden + (1.0 - (hidden / -TUCK_REACH).exp()) * TUCK;
    length.min(longest).min(before)
}

pub fn unfold_seconds(moved: f64) -> f64 {
    (moved.abs() / 700.0 + 0.1).min(0.42)
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Pleat {
    pub from: f64,
    pub to: f64,
    pub top: f64,
    pub height: f64,
    pub shade: f64,
}

pub fn pleat(index: usize, length: f64, folded: f64, remaining: f64) -> Option<Pleat> {
    let folded = folded.clamp(0.0, length.max(0.0));
    let start = length - folded;
    let shown = (folded - remaining.max(0.0)).clamp(0.0, folded);
    let squeeze = if folded > 0.0 { shown / folded } else { 1.0 };
    let place = |at: f64| start + (at - start).max(0.0) * squeeze;
    let flat = Pleat { from: 0.0, to: start, top: 0.0, height: start, shade: 0.0 };
    let Some(crease) = index.checked_sub(1) else { return Some(flat) };
    let count = (folded / PLEAT).ceil() as usize;
    if crease >= count {
        return None;
    }
    let to = length - (count - 1 - crease) as f64 * PLEAT;
    let from = (to - PLEAT).max(start);
    let side = if (count - crease).is_multiple_of(2) { 1.0 } else { -1.0 };
    let shade = side * SHADE * (1.0 - squeeze * squeeze).max(0.0).sqrt();
    Some(Pleat { from, to, top: place(from), height: place(to) - place(from), shade })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn paper_opens_as_it_scrolls_and_never_folds_again() {
        let closed = folded(300.0, longest(3), longest(3));
        let nearer = folded(100.0, longest(3), closed);
        assert!(nearer < closed && folded(300.0, longest(3), nearer) == nearer);
        assert_eq!((folded(-5.0, 400.0, 400.0), folded(1e6, 400.0, 500.0)), (0.0, 400.0));
        assert_eq!((unfold_seconds(-70.0), unfold_seconds(9000.0)), (0.2, 0.42));
    }

    #[test]
    fn pleats_cover_the_paper_without_gaps_and_end_at_the_visible_edge() {
        let (length, remaining) = (500.0, 160.0);
        let folded = folded(remaining, 426.0, 426.0);
        let pleats: Vec<_> = (0..).map_while(|index| pleat(index, length, folded, remaining)).collect();
        assert!(pleats.len() > 4);
        for pair in pleats.windows(2) {
            assert!((pair[0].to - pair[1].from).abs() < 1e-9 && (pair[0].top + pair[0].height - pair[1].top).abs() < 1e-9);
        }
        let last = pleats.last().unwrap();
        assert_eq!(last.to, length);
        assert!((last.top + last.height - (length - remaining)).abs() < 1e-9);
        assert!(pleats[2..].windows(2).all(|pair| pair[0].shade * pair[1].shade < 0.0));
    }

    #[test]
    fn open_paper_is_one_flat_sheet() {
        let sheet = pleat(0, 500.0, 0.0, 0.0).unwrap();
        assert_eq!((sheet.height, sheet.shade, pleat(1, 500.0, 0.0, 0.0)), (500.0, 0.0, None));
    }
}
