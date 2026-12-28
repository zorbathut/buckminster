//! How a line of an output stream is written to Android's log (streams.rs): as one numbered message, or several when it is longer than one may be.

/// The messages `line` becomes, each its number, counted on in `number`, then `+` when the line goes on in the next message or `|` when it ends there, and at most `chunk` bytes of the line.
pub fn messages(line: &[u8], number: &mut u64, chunk: usize) -> Vec<String> {
    // The log takes C strings; NULs, and bytes that are no text, come out as the replacement character.
    let text = String::from_utf8_lossy(line).replace('\0', "\u{fffd}");
    let mut rest = text.as_str();
    let mut messages = Vec::new();
    loop {
        let mut end = rest.len().min(chunk);
        while !rest.is_char_boundary(end) {
            end -= 1;
        }
        let (head, tail) = rest.split_at(end);
        *number += 1;
        let more = if tail.is_empty() { '|' } else { '+' };
        messages.push(format!("{number}{more}{head}"));
        if tail.is_empty() {
            return messages;
        }
        rest = tail;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[buckminster_test_support::test]
    fn each_line_is_a_numbered_message() {
        let mut number = 0;
        assert_eq!(messages(b"one", &mut number, 10), ["1|one"]);
        assert_eq!(messages(b"", &mut number, 10), ["2|"]);
        assert_eq!(messages(b"a\0b", &mut number, 10), ["3|a\u{fffd}b"]);
    }

    // The cut never falls inside a character.
    #[buckminster_test_support::test]
    fn a_long_line_is_cut_into_messages_that_say_it_goes_on() {
        let mut number = 0;
        assert_eq!(
            messages("abcd\u{e9}f".as_bytes(), &mut number, 5),
            ["1+abcd", "2|\u{e9}f"]
        );
        assert_eq!(messages(b"abcde", &mut number, 5), ["3|abcde"]);
    }
}
