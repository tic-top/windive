#![allow(non_snake_case)] // lib name SkydiveCore matches the shipped SkydiveCore.dll / libSkydiveCore.a
//! Platform-neutral logic shared by the macOS and Windows clients.
//!
//! The platform layers keep everything that touches the OS (capture, encoding,
//! input injection, UI). Everything here is plain computation over values they
//! pass in, so one implementation serves both clients.
//!
//! Hot-path entry points (called once per video frame) are exported as a plain
//! C ABI in [`ffi`] and declared in `include/SkydiveCore.h`; they take raw
//! pointers and never allocate.

pub mod annotations;
pub mod application;
pub mod cadence;
pub mod commands;
pub mod composer_motion;
pub mod diagnostics;
pub mod display;
pub mod ffi;
pub mod ffi_annotations;
pub mod ffi_application;
pub mod ffi_commands;
pub mod ffi_composer_motion;
pub mod ffi_control;
pub mod ffi_diagnostics;
pub mod ffi_display;
pub mod ffi_frame;
pub mod ffi_inspection;
pub mod ffi_motion;
mod ffi_reservation;
pub mod ffi_session;
pub mod ffi_ui;
pub mod frame;
pub mod history;
pub mod inspection;
pub mod motion;
pub mod nack;
mod reservation;
pub mod session;
pub mod session_api;
pub mod session_info;
pub mod swift_math;
pub mod ui;

pub use cadence::VideoCadence;
