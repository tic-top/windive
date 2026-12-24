use std::slice;

use crate::composer_placement::ComposerRect;
use crate::glass_regions::{self, Contour, GlassHit, GlassPoint, PanelPress, Region};

#[repr(C)]
#[derive(Clone, Copy)]
pub struct GlassRegion {
    pub frame: ComposerRect,
    pub radius: f64,
    pub contour: *const GlassPoint,
    pub contour_count: usize,
    pub contour_width: f64,
    pub contour_height: f64,
    pub drags: bool,
}

impl GlassRegion {
    unsafe fn read(&self) -> Region<'_> {
        let contour = (!self.contour.is_null() && self.contour_count > 2).then(|| Contour {
            points: unsafe { slice::from_raw_parts(self.contour, self.contour_count) },
            width: self.contour_width,
            height: self.contour_height,
        });
        Region { frame: self.frame, radius: self.radius, contour, drags: self.drags }
    }
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_glass_hit(
    regions: *const GlassRegion,
    count: usize,
    x: f64,
    y: f64,
    shows_close: bool,
) -> GlassHit {
    let regions = if regions.is_null() { &[] } else { unsafe { slice::from_raw_parts(regions, count) } };
    glass_regions::hit(regions.iter().map(|region| unsafe { region.read() }), x, y, shows_close)
}

#[allow(clippy::missing_safety_doc)]
#[unsafe(no_mangle)]
pub unsafe extern "C" fn skydive_glass_hovers(header: *const GlassRegion, x: f64, y: f64, shown: bool) -> bool {
    unsafe { header.as_ref() }.is_some_and(|header| glass_regions::hovers(&unsafe { header.read() }, x, y, shown))
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_panel_press(dx: f64, dy: f64, compact: bool) -> PanelPress {
    glass_regions::press(dx, dy, compact)
}
