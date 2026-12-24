fn rightward(letter: char) -> bool {
    matches!(u32::from(letter),
        0x0590..=0x065F | 0x066A..=0x06EF | 0x06FA..=0x08FF | 0x200F | 0xFB1D..=0xFDFF | 0xFE70..=0xFEFC
        | 0x10800..=0x10FFF | 0x1E800..=0x1EFFF)
}

pub fn rtl(text: impl IntoIterator<Item = char>) -> bool {
    text.into_iter()
        .find(|letter| letter.is_alphabetic() || matches!(letter, '\u{200E}' | '\u{200F}'))
        .is_some_and(rightward)
}

#[cfg(test)]
mod tests {
    use super::rtl;

    #[test]
    fn the_first_strong_letter_sets_the_direction() {
        for text in ["שלום", "123 مرحبا", "“שלום” hello", "\u{200F}12"] {
            assert!(rtl(text.chars()), "{text}");
        }
        for text in ["", "12:30", "hello שלום", "中文 שלום", "\u{200E}שלום"] {
            assert!(!rtl(text.chars()), "{text}");
        }
    }
}
