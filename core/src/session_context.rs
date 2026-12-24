use serde_json::Value;

use crate::display::STRIP;
use crate::inspection::geometry::{Size, detail_size};
use crate::inspection::scale::scaled_video_size;

const LIMIT: usize = 32_768;
const TEXT_POINTS: f64 = 20.0;

fn numbers<const N: usize>(value: &Value) -> Option<[f64; N]> {
    let items = value.as_array()?.iter().map(|item| item.as_f64().filter(|number| number.is_finite()));
    items.collect::<Option<Vec<_>>>()?.try_into().ok()
}

fn size(value: &Value) -> Option<Size> {
    numbers(value).map(|[width, height]| Size::new(width, height))
}

struct Display {
    bounds: [f64; 4],
    points: Size,
    native: Size,
}

fn display(value: &Value) -> Option<Display> {
    Some(Display { bounds: numbers(&value["bounds"])?, points: size(&value["points"])?, native: size(&value["native"])? })
}

fn text_size(points: Size, picture: Size) -> f64 {
    ((picture.width / points.width * TEXT_POINTS * 10.0).round() / 10.0).clamp(1.0, 256.0)
}

fn single(points: Size, native: Size, scale: Option<&str>, lettered: bool) -> Option<String> {
    let video = scaled_video_size(points, native, 0.0, scale)?;
    let coordinates = match detail_size(points, native, None) {
        Some(detail) => {
            format!("Screen {}×{}, inspect {}×{}.", video.width, video.height, detail.width, detail.height)
        }
        None => format!("Screen: {} x {}. Coordinates are pixels in the image.", video.width, video.height),
    };
    Some(if lettered { format!("{coordinates}\nDefault text1 SIZE={}", text_size(points, video)) } else { coordinates })
}

fn several(displays: &[Display], scale: Option<&str>, lettered: bool) -> String {
    let picture = |display: &Display| scaled_video_size(display.points, display.native, STRIP as f64, scale);
    let sizes: Option<Vec<_>> =
        displays.iter().map(|display| Some(text_size(display.points, picture(display)?))).collect();
    let sizes = sizes.filter(|_| lettered);
    let lines: Vec<_> = displays
        .iter()
        .enumerate()
        .map(|(index, display)| {
            let [left, top, right, bottom] = display.bounds.map(f64::round);
            let size = sizes.as_ref().map(|sizes| format!(" SIZE={}", sizes[index])).unwrap_or_default();
            format!("{}=({left},{top},{right},{bottom}){size}", index + 1)
        })
        .collect();
    format!("Display IDs in thumbnail order (left,top,right,bottom in desktop points):\n{}", lines.join("\n"))
}

pub fn describe(screen: &Value, lettered: bool) -> Option<String> {
    let displays = match &screen["displays"] {
        Value::Null => Vec::new(),
        Value::Array(items) => items.iter().map(display).collect::<Option<Vec<_>>>()?,
        _ => return None,
    };
    let scale = screen["scale"].as_str();
    let context = if displays.len() > 1 {
        several(&displays, scale, lettered)
    } else {
        single(size(&screen["points"])?, size(&screen["native"])?, scale, lettered)?
    };
    (context.len() <= LIMIT).then_some(context)
}

pub fn with_guidance(mut context: String, instructions: &str, save_folder: &str) -> Option<String> {
    let custom = match instructions.trim() {
        "" => String::new(),
        _ => format!("\n\nUser's custom instructions:\n{instructions}"),
    };
    let folder = format!("\nDefault save folder: {}", quoted(save_folder));
    if !save_folder.is_empty() && context.len() + folder.len() + custom.len() <= LIMIT {
        context.push_str(&folder);
    }
    context.push_str(&custom);
    (!context.is_empty()).then_some(context)
}

fn quoted(text: &str) -> String {
    let mut quoted = String::from("\"");
    for character in text.chars() {
        match character {
            '\\' => quoted.push_str("\\\\"),
            '"' => quoted.push_str("\\\""),
            '\n' => quoted.push_str("\\n"),
            '\r' => quoted.push_str("\\r"),
            '\t' => quoted.push_str("\\t"),
            '\0' => quoted.push_str("\\0"),
            control if control < ' ' || control == '\x7f' => {
                quoted.push_str(&format!("\\u{{{:X}}}", control as u32));
            }
            other => quoted.push(other),
        }
    }
    quoted.push('"');
    quoted
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn too_many_displays_leave_the_context_out() {
        let displays = |count: usize| {
            let one = json!({"bounds": [0, 0, 1920, 1080], "points": [1920, 1080], "native": [1920, 1080]});
            json!({"displays": vec![one; count]})
        };
        assert!(describe(&displays(1000), true).is_some_and(|context| context.len() <= LIMIT));
        assert_eq!(describe(&displays(2000), true), None);
    }
    #[test]
    fn a_full_context_drops_the_save_folder_before_the_instructions() {
        let line = "\nDefault save folder: \"/a\"".len() + "\n\nUser's custom instructions:\n".len();
        let context = |count: usize| with_guidance("s".into(), &"x".repeat(count), "/a").unwrap();
        let room = LIMIT - line - 1;
        assert_eq!(context(room).len(), LIMIT);
        assert!(context(room).contains("Default save folder"));
        assert!(!context(room + 1).contains("Default save folder"));
        assert!(context(room + 1).ends_with(&"x".repeat(room + 1)));
    }
}
