use crate::composer_motion::fold_width;
use crate::motion::ease_smoothstep;
use crate::visual::blossom::{self, Wall};
use crate::visual::sine_and_cosine;

const BAR_RADIUS: f64 = 20.0;
const CONTENT_GONE: f64 = 0.42;
const CONTENT_FADE: f64 = 0.41;
const FARTHEST_BLUR: f64 = 6.0;
const CORNER_STEPS: usize = 32;

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Header {
    pub width: f64,
    pub height: f64,
    pub radius: f64,
    pub petals: f64,
    pub face_opacity: f64,
    pub face_blur: f64,
    pub content_opacity: f64,
    pub content_blur: f64,
}

fn within(value: f64) -> f64 {
    if value >= 0.0 { value.min(1.0) } else { 0.0 }
}

fn blooming(progress: f64, bar_width: f64, diameter: f64) -> f64 {
    within(1.0 - (1.0 - progress) * ((bar_width - diameter) / diameter).max(1.0))
}

pub fn height(rest: f64, progress: f64, bar_width: f64, diameter: f64) -> f64 {
    let least = if diameter < rest { diameter } else { rest };
    let folded = within(progress);
    let shrunk = rest + (3.0 - (folded + folded)) * (folded * (folded * (least - rest)));
    let bloom = blooming(progress, bar_width, diameter);
    shrunk + (diameter - least) * (bloom * bloom * (3.0 - (bloom + bloom)))
}

pub fn header(progress: f64, bar_width: f64, rest_height: f64, diameter: f64, reduce_motion: bool) -> Header {
    let petals = ease_smoothstep(blooming(progress, bar_width, diameter));
    let face_opacity = ease_smoothstep(within(progress + progress - 1.0));
    let content_opacity = ease_smoothstep(within((CONTENT_GONE - progress) / CONTENT_FADE));
    let blur = if reduce_motion { 0.0 } else { FARTHEST_BLUR };
    Header {
        width: fold_width(progress, bar_width, diameter),
        height: height(rest_height, progress, bar_width, diameter),
        radius: BAR_RADIUS + (diameter / 2.0 - BAR_RADIUS) * petals,
        petals,
        face_opacity,
        face_blur: blur * (1.0 - face_opacity),
        content_opacity,
        content_blur: blur * (1.0 - content_opacity),
    }
}

pub struct Quadrant {
    points: [(f64, f64); CORNER_STEPS + 3],
    count: usize,
}

impl Quadrant {
    pub fn new(half_width: f64, half_height: f64, radius: f64) -> Self {
        let radius = radius.min(half_width).min(half_height).max(0.0);
        let mut quadrant = Self { points: [(0.0, 0.0); CORNER_STEPS + 3], count: 0 };
        quadrant.add((half_width, 0.0));
        for step in 0..=CORNER_STEPS {
            let (sine, cosine) = sine_and_cosine(step as f64 / CORNER_STEPS as f64 * std::f64::consts::FRAC_PI_2);
            quadrant.add((half_width - radius + radius * cosine, half_height - radius + radius * sine));
        }
        quadrant.add((0.0, half_height));
        quadrant
    }

    fn add(&mut self, point: (f64, f64)) {
        if self.count == 0 || self.points[self.count - 1] != point {
            self.points[self.count] = point;
            self.count += 1;
        }
    }

    pub fn points(&self) -> &[(f64, f64)] {
        &self.points[..self.count]
    }

    fn reach(&self, right: f64, down: f64) -> f64 {
        let (mut low, mut high) = (0, self.count - 1);
        while high - low > 1 {
            let middle = (low + high) / 2;
            let (x, y) = self.points[middle];
            if right * y < down * x { low = middle } else { high = middle }
        }
        let ((x, y), (next_x, next_y)) = (self.points[low], self.points[high]);
        let (across, along) = (next_x - x, next_y - y);
        (x * along - y * across) / (right * along - down * across)
    }
}

pub fn contour_point(
    wall: &Wall,
    quadrant: &Quadrant,
    (width, height): (f64, f64),
    petals: f64,
    rotation: f64,
    index: usize,
) -> (f64, f64) {
    let (half_width, half_height) = (width / 2.0, height / 2.0);
    let angle = blossom::contour_angle(rotation, index, blossom::contour_points(width, height));
    let bloomed = blossom::petal_radius(wall, half_width, half_height, rotation, angle);
    let radius = if petals < 1.0 {
        let (sine, cosine) = sine_and_cosine(angle);
        let bar = quadrant.reach(half_width * cosine.abs(), half_height * sine.abs());
        bar + petals * (bloomed - bar)
    } else {
        bloomed
    };
    blossom::placed(half_width, half_height, angle, radius)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_header_is_a_bar_at_one_end_and_a_blossom_at_the_other() {
        let bar = header(0.0, 240.0, 36.0, 54.0, false);
        assert_eq!((bar.width, bar.height, bar.radius, bar.petals), (240.0, 36.0, 20.0, 0.0));
        assert_eq!((bar.face_opacity, bar.content_opacity, bar.content_blur), (0.0, 1.0, 0.0));
        let orb = header(1.0, 240.0, 36.0, 54.0, false);
        assert_eq!((orb.width, orb.height, orb.radius, orb.petals), (54.0, 54.0, 27.0, 1.0));
        assert_eq!((orb.face_opacity, orb.content_opacity, orb.content_blur), (1.0, 0.0, 6.0));
    }

    #[test]
    fn petals_open_only_once_the_bar_is_two_blossoms_wide() {
        let bloom = |progress| header(progress, 240.0, 36.0, 54.0, false);
        assert!((bloom(0.7).width, bloom(0.7).petals, bloom(0.7).height) == (bloom(0.7).width, 0.0, 36.0));
        let start = 1.0 - 54.0 / 186.0;
        assert!((bloom(start).width - 108.0).abs() < 1e-9 && bloom(start).petals < 1e-12);
        assert!(bloom(start + 0.01).petals > 0.0);
    }

    #[test]
    fn reduced_motion_never_blurs() {
        for step in 0..=20 {
            let header = header(f64::from(step) / 20.0, 240.0, 36.0, 54.0, true);
            assert_eq!((header.face_blur, header.content_blur), (0.0, 0.0));
        }
    }

    #[test]
    fn the_contour_moves_from_the_bar_to_the_blossom() {
        let wall = Wall::default();
        let quadrant = Quadrant::new(40.0, 22.0, 22.0);
        for index in 0..168 {
            let point = |petals| contour_point(&wall, &quadrant, (80.0, 44.0), petals, 0.0, index);
            assert_eq!(point(1.0), blossom::contour_point(&wall, 80.0, 44.0, 0.0, index));
            let (x, y) = point(0.0);
            let beyond = ((x - 40.0).abs() - 18.0).max(0.0);
            let edge = if beyond > 0.0 { beyond.hypot(y - 22.0) } else { (y - 22.0).abs() };
            assert!((edge - 22.0).abs() < 0.02, "{index}: {edge}");
        }
    }
}
