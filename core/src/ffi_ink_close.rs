use crate::annotations::closing::{self, Closer, Fade, Pointer};
use crate::ffi_annotations::SkydiveAnnotations;
use crate::ffi_ink::guarded;
use crate::inspection::geometry::Rect;

const IDLE: Closer = Closer {
    probe: 0,
    panel: Rect::new(0.0, 0.0, 0.0, 0.0),
    button: Rect::new(0.0, 0.0, 0.0, 0.0),
    wait: -1.0,
    columns: 0,
    rows: 0,
    kind: 0,
    visible: false,
    accepts: false,
    animated: false,
    grabs: false,
};

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_hover(
    handle: *mut SkydiveAnnotations,
    pointer: Pointer,
    obstacles: *const Rect,
    count: u32,
) -> Closer {
    let finite = [pointer.x, pointer.y, pointer.scale, pointer.now].iter().all(|value| value.is_finite());
    if (obstacles.is_null() && count > 0) || !finite || !pointer.visible.finite() {
        return IDLE;
    }
    let obstacles = if count == 0 { &[] } else { unsafe { std::slice::from_raw_parts(obstacles, count as usize) } };
    guarded(handle, |handle| Some(handle.board.hover(pointer, obstacles))).unwrap_or(IDLE)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_ink_probed(handle: *mut SkydiveAnnotations, alpha: *const u8, count: u32) -> Closer {
    let alpha =
        if alpha.is_null() || count == 0 { &[] } else { unsafe { std::slice::from_raw_parts(alpha, count as usize) } };
    guarded(handle, |handle| Some(handle.board.probed(alpha))).unwrap_or(IDLE)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_ink_button_fade(from: f64, shown: bool, still: bool, elapsed: f64) -> Fade {
    if !from.is_finite() || !elapsed.is_finite() {
        return closing::fade(1.0, shown, still, f64::MAX);
    }
    closing::fade(from.clamp(0.0, 1.0), shown, still, elapsed.max(0.0))
}
