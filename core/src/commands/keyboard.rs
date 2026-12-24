use unicode_segmentation::UnicodeSegmentation;

use super::Failure;

pub const PIECE_UNITS: usize = 16;

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Focus {
    Ordinary,
    Password,
    Unavailable,
}

impl Focus {
    pub fn parse(name: &str) -> Result<Self, Failure> {
        match name {
            "ordinary" => Ok(Self::Ordinary),
            "password" => Ok(Self::Password),
            "unavailable" => Ok(Self::Unavailable),
            _ => Err(Failure::Unsupported),
        }
    }

    pub fn permits_keyboard(self) -> bool {
        match self {
            Self::Ordinary => true,
            Self::Password | Self::Unavailable => false,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Window {
    Same,
    Changed,
    Unknown,
}

impl Window {
    pub fn parse(name: &str) -> Result<Self, Failure> {
        match name {
            "same" => Ok(Self::Same),
            "changed" => Ok(Self::Changed),
            "unknown" => Ok(Self::Unknown),
            _ => Err(Failure::Unsupported),
        }
    }

    pub fn continues_text(self) -> bool {
        match self {
            Self::Same => true,
            Self::Changed | Self::Unknown => false,
        }
    }
}

fn units(text: &str) -> usize {
    text.encode_utf16().count()
}

fn characters(text: &str) -> Vec<&str> {
    let mut characters = Vec::new();
    for grapheme in text.graphemes(true) {
        if units(grapheme) <= PIECE_UNITS {
            characters.push(grapheme);
        } else {
            characters.extend(grapheme.split("").filter(|scalar| !scalar.is_empty()));
        }
    }
    characters
}

pub fn pieces(text: &str) -> Vec<Vec<&str>> {
    let mut pieces: Vec<Vec<&str>> = Vec::new();
    let mut room = 0;
    for character in characters(text) {
        let size = units(character);
        if size > room {
            pieces.push(Vec::new());
            room = PIECE_UNITS;
        }
        room -= size;
        pieces.last_mut().expect("a piece").push(character);
    }
    pieces
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn pieces_keep_every_character_whole_within_the_limit() {
        assert!(pieces("").is_empty());
        let family = "\u{1F468}\u{200D}\u{1F469}\u{200D}\u{1F467}";
        let stacked = format!("e{}", "\u{301}".repeat(40));
        for text in ["a".repeat(4097), "😀".repeat(20), format!("{}{family}", "a".repeat(10)), stacked] {
            let pieces = pieces(&text);
            assert_eq!(pieces.concat().concat(), text);
            assert!(pieces.iter().all(|piece| (1..=PIECE_UNITS).contains(&units(&piece.concat()))));
        }
        assert_eq!(pieces(&format!("{}{family}", "a".repeat(10)))[1], [family]);
    }

    #[test]
    fn only_a_confirmed_ordinary_field_permits_the_keyboard() {
        let permitted = ["ordinary", "password", "unavailable"].map(|name| Focus::parse(name).unwrap().permits_keyboard());
        assert_eq!(permitted, [true, false, false]);
        assert_eq!(Focus::parse("other"), Err(Failure::Unsupported));
    }

    #[test]
    fn text_continues_only_in_the_window_it_started_in() {
        let continued = ["same", "changed", "unknown"].map(|name| Window::parse(name).unwrap().continues_text());
        assert_eq!(continued, [true, false, false]);
        assert_eq!(Window::parse("other"), Err(Failure::Unsupported));
    }
}
