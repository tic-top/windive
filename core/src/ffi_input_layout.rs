use crate::input_layout::{self, InputGrowth, InputGrowthSample, InputLayout, InputLimits};

#[unsafe(no_mangle)]
pub extern "C" fn skydive_input_limits(panel_width: f64, visible_height: f64) -> InputLimits {
    input_layout::limits(panel_width, visible_height)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_input_layout(width: f64, buttons: f64, text_height: f64, expansion: f64) -> InputLayout {
    input_layout::place(width, buttons, text_height, expansion)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_input_spring_response(submitting: bool) -> f64 {
    input_layout::spring_response(submitting)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_input_grow(growth: InputGrowth, submitting: bool, elapsed: f64) -> InputGrowthSample {
    input_layout::grow(growth, submitting, elapsed)
}
