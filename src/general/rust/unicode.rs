//! Unicode utilities for strings that cross to C#, whose indices count UTF-16 code units: here rather than in the text package, which renders text, since the desktop host's assistive-tech bridge needs them whether or not a game uses that package.

/// `index` (UTF-16) as a byte index into `text`, or an error naming it when it's past the end or splits a surrogate pair.
pub fn byte_index(text: &str, index: u32) -> Result<usize, String> {
    let mut units = 0u32;
    for (byte, character) in text.char_indices() {
        if units == index {
            return Ok(byte);
        }
        units += character.len_utf16() as u32;
        if units > index {
            return Err(format!("UTF-16 index {index} splits a surrogate pair"));
        }
    }
    if units == index {
        return Ok(text.len());
    }
    Err(format!(
        "UTF-16 index {index} is past the end of a {units}-unit text"
    ))
}

/// `byte` (a character boundary in `text`) as a UTF-16 index.
pub fn utf16_index(text: &str, byte: usize) -> u32 {
    text[..byte].encode_utf16().count() as u32
}

#[cfg(test)]
mod tests {
    use super::{byte_index, utf16_index};

    #[buckminster_test_support::test]
    fn utf16_indices_convert_through_surrogate_pairs() {
        let text = "a👍b";
        assert_eq!(byte_index(text, 1), Ok(1));
        assert_eq!(byte_index(text, 3), Ok(5));
        assert_eq!(byte_index(text, 4), Ok(6));
        assert!(byte_index(text, 2).is_err(), "inside the pair");
        assert!(byte_index(text, 5).is_err(), "past the end");
        assert_eq!(utf16_index(text, 5), 3);
    }
}
