pub mod dock;
mod edge;
pub mod follow;
pub mod motion;
pub mod outline;
mod segment;
pub mod treatment;

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Vector {
    pub x: f64,
    pub y: f64,
}

impl Vector {
    pub const ZERO: Self = Self { x: 0.0, y: 0.0 };

    pub(crate) fn scaled(self, factor: f64) -> Self {
        Self { x: self.x * factor, y: self.y * factor }
    }

    pub(crate) fn divided(self, factor: f64) -> Self {
        Self { x: self.x / factor, y: self.y / factor }
    }

    pub(crate) fn length(self) -> f64 {
        self.x.hypot(self.y)
    }
}

impl std::ops::Add for Vector {
    type Output = Self;

    fn add(self, other: Self) -> Self {
        Self { x: self.x + other.x, y: self.y + other.y }
    }
}

impl std::ops::Sub for Vector {
    type Output = Self;

    fn sub(self, other: Self) -> Self {
        Self { x: self.x - other.x, y: self.y - other.y }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct List<T, const N: usize> {
    items: [T; N],
    count: usize,
}

impl<T: Copy + Default, const N: usize> Default for List<T, N> {
    fn default() -> Self {
        Self { items: [T::default(); N], count: 0 }
    }
}

impl<T, const N: usize> List<T, N> {
    pub fn push(&mut self, item: T) -> bool {
        let fits = self.count < N;
        if fits {
            self.items[self.count] = item;
            self.count += 1;
        }
        fits
    }
}

impl<T: Copy + Default, const N: usize> FromIterator<T> for List<T, N> {
    fn from_iter<I: IntoIterator<Item = T>>(items: I) -> Self {
        let mut list = Self::default();
        items.into_iter().take(N).for_each(|item| {
            list.push(item);
        });
        list
    }
}

impl<T, const N: usize> std::ops::Deref for List<T, N> {
    type Target = [T];

    fn deref(&self) -> &[T] {
        &self.items[..self.count]
    }
}

impl<T, const N: usize> std::ops::DerefMut for List<T, N> {
    fn deref_mut(&mut self) -> &mut [T] {
        &mut self.items[..self.count]
    }
}

pub(crate) fn unit(value: f64) -> f64 {
    if value >= 0.0 { value.min(1.0) } else { 0.0 }
}

pub(crate) fn smooth(value: f64) -> f64 {
    crate::motion::ease_smoothstep(unit(value))
}
