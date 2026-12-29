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
pub mod capture;
pub mod commands;
pub mod composer_motion;
pub mod composer_placement;
pub mod cursor;
pub mod diagnostics;
pub mod display;
pub mod ffi;
pub mod ffi_annotations;
pub mod ffi_application;
mod ffi_capture;
pub mod ffi_commands;
pub mod ffi_composer_motion;
pub mod ffi_composer_placement;
pub mod ffi_control;
pub mod ffi_cursor;
pub mod ffi_cursor_dock;
pub mod ffi_diagnostics;
pub mod ffi_display;
pub mod ffi_flight;
pub mod ffi_frame;
pub mod ffi_glass;
pub mod ffi_glass_regions;
pub mod ffi_ink;
pub mod ffi_ink_brush;
pub mod ffi_ink_avoidance;
pub mod ffi_ink_close;
pub mod ffi_ink_cursor;
pub mod ffi_ink_selection;
pub mod ffi_input_layout;
pub mod ffi_inspection;
mod ffi_microphone_audio;
pub mod ffi_motion;
pub mod ffi_permission_flight;
mod ffi_recording;
mod ffi_reservation;
pub mod ffi_scenes;
pub mod ffi_session;
pub mod ffi_settings;
pub mod ffi_speech_meter;
pub mod ffi_stroke;
pub mod ffi_submit;
pub mod ffi_swipe;
pub mod ffi_tasks;
pub mod ffi_treatment;
pub mod ffi_ui;
pub mod ffi_usage;
pub mod ffi_video_scale;
pub mod ffi_visual;
pub mod flight;
pub mod frame;
pub mod glass;
pub mod glass_regions;
pub mod history;
pub mod input_layout;
pub mod inspection;
mod microphone_audio;
pub mod motion;
pub mod nack;
pub mod network;
pub mod permission_flight;
pub mod pointer_acceleration;
pub mod recording;
pub mod reservation;
pub mod session;
pub mod session_api;
mod session_context;
pub mod session_info;
pub mod settings;
pub mod speech_meter;
pub mod submit;
pub mod swift_math;
pub mod tasks;
pub mod ui;
pub mod usage;
pub mod visual;

pub use cadence::VideoCadence;
