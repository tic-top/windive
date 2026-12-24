use crate::permission_flight::{self, Capture, Event, Frame, Move, Phase, Placement, Pulse, Rect, Spring};

#[unsafe(no_mangle)]
#[allow(clippy::missing_safety_doc)]
pub unsafe extern "C" fn skydive_permission_flight_advance(spring: *mut Spring, now: f64) -> bool {
    unsafe { spring.as_mut() }.is_none_or(|spring| spring.advance(now))
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_permission_flight_arc(progress: f64, source: Rect, destination: Rect) -> Rect {
    permission_flight::arc(progress, source, destination)
}

#[unsafe(no_mangle)]
#[allow(clippy::missing_safety_doc)]
pub unsafe extern "C" fn skydive_permission_flight_frame(
    progress: f64,
    source: *const Capture,
    destination: *const Capture,
    frame: *mut Frame,
) -> bool {
    match unsafe { (source.as_ref(), destination.as_ref(), frame.as_mut()) } {
        (Some(source), Some(destination), Some(frame)) => {
            *frame = permission_flight::frame(progress, source, destination);
            true
        }
        _ => false,
    }
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_permission_flight_on_screen(rect: Rect, screen: Rect) -> Rect {
    permission_flight::on_screen(rect, screen)
}

#[unsafe(no_mangle)]
#[allow(clippy::missing_safety_doc)]
pub unsafe extern "C" fn skydive_permission_panel_place(
    settings: Rect,
    heading: *const Rect,
    primary_height: f64,
    width: f64,
    height: f64,
) -> Placement {
    permission_flight::place(settings, unsafe { heading.as_ref() }.copied(), primary_height, width, height)
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_permission_arrow_pulse(visible: f64, hovering: bool, hovered: f64) -> Pulse {
    permission_flight::arrow_pulse(visible, hovering.then_some(hovered))
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_permission_stops_waiting(requested: f64, opened: bool, launched: f64) -> bool {
    permission_flight::stops_waiting(requested, opened.then_some(launched))
}

#[unsafe(no_mangle)]
pub extern "C" fn skydive_permission_flight_next(phase: u8, event: u8, flies: bool) -> Move {
    match (Phase::ALL.get(usize::from(phase)), Event::ALL.get(usize::from(event))) {
        (Some(phase), Some(event)) => permission_flight::next(*phase, *event, flies),
        _ => Move::default(),
    }
}
