use crate::annotations::ANTS;

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Ants {
    pub width: f64,
    pub dash: f64,
    pub shift: f64,
    pub seconds: f64,
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_ink_ants() -> Ants {
    ANTS
}
