pub mod anchor;
pub mod clock;
pub mod composer;
pub mod focus;
pub mod landing;
pub mod pose;
pub mod pull;
pub mod spring;
pub mod swipe;
pub mod tile;

pub use crate::cursor::Vector;

pub use crate::inspection::geometry::Rect;

pub(crate) trait Bounds: Sized {
    fn middle(self) -> Vector;
    fn square(center: Vector, side: f64) -> Self;
    fn inset(self, by: f64) -> Self;
    fn side(self) -> f64;
}

impl Bounds for Rect {
    fn middle(self) -> Vector {
        Vector { x: self.x + self.width * 0.5, y: self.y + self.height * 0.5 }
    }

    fn square(center: Vector, side: f64) -> Self {
        let outset = side * -0.5;
        Self { x: center.x, y: center.y, width: 0.0, height: 0.0 }.inset(outset)
    }

    fn inset(self, by: f64) -> Self {
        Self { x: self.x + by, y: self.y + by, width: self.width - 2.0 * by, height: self.height - 2.0 * by }
    }

    fn side(self) -> f64 {
        crate::swift_math::min(self.width, self.height)
    }
}

pub(crate) use crate::cursor::{smooth as eased, unit};
