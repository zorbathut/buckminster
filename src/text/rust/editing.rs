//! Caret and selection queries over a placed paragraph, for a text field that keeps its own buffer and selection: where a point lands, where a caret or a selection draws, and where each editing motion goes. Stateless like the rest of the library; the caller carries the caret and its preferred x. Indices are UTF-16 code units, as the caller's strings count them, converted here, at the one seam where text crosses from C#.

use parley::editing::{Cursor, Selection};
use parley::{Affinity, Layout};

use buckminster_core::ffi::{buckminster_enum, buckminster_struct};

/// Which side of a line break or a direction change a caret sits on when one index has two places: upstream belongs with the text before it (the end of a wrapped line), downstream with the text after it.
#[buckminster_enum(public)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum TextAffinity {
    Downstream = 0,
    Upstream = 1,
}

/// A caret: a UTF-16 index into the text, and its affinity.
#[buckminster_struct(public, extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct TextCaret {
    pub index: u32,
    pub affinity: TextAffinity,
}

/// A box in logical units from the paragraph's top-left: a caret's (zero wide) or one piece of a selection's.
#[buckminster_struct(public, extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct TextBox {
    pub x: f32,
    pub y: f32,
    pub width: f32,
    pub height: f32,
}

/// A range of the text, as UTF-16 indices, end exclusive.
#[buckminster_struct(public, extended)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct TextSpan {
    pub start: u32,
    pub end: u32,
}

/// Where an editing motion takes a caret.
#[buckminster_enum(public)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum TextMotion {
    /// One cluster left or right on screen (bidi text moves visually).
    Left = 0,
    Right = 1,
    /// A word left or right on screen.
    WordLeft = 2,
    WordRight = 3,
    /// The start or end of the caret's line as laid out (a wrapped line's, not the paragraph's).
    LineStart = 4,
    LineEnd = 5,
    /// The line above or below, at the caller's preferred x.
    Up = 6,
    Down = 7,
    /// Where Backspace deletes back to: the previous character, or the whole cluster for an emoji or a line break (an accented letter or a Devanagari cluster loses one character at a time). Not a caret position: it can be inside a cluster.
    DeleteBackward = 8,
    /// Where Delete deletes forward to: the end of the next cluster.
    DeleteForward = 9,
    /// The previous or next word boundary in reading order, for deleting a word.
    WordBackward = 10,
    WordForward = 11,
}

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

fn cursor(layout: &Layout<()>, text: &str, caret: TextCaret) -> Result<Cursor, String> {
    let affinity = match caret.affinity {
        TextAffinity::Downstream => Affinity::Downstream,
        TextAffinity::Upstream => Affinity::Upstream,
    };
    Ok(Cursor::from_byte_index(
        layout,
        byte_index(text, caret.index)?,
        affinity,
    ))
}

fn caret_of(text: &str, cursor: Cursor) -> TextCaret {
    TextCaret {
        index: utf16_index(text, cursor.index()),
        affinity: match cursor.affinity() {
            Affinity::Downstream => TextAffinity::Downstream,
            Affinity::Upstream => TextAffinity::Upstream,
        },
    }
}

fn at_byte(text: &str, byte: usize) -> TextCaret {
    TextCaret {
        index: utf16_index(text, byte),
        affinity: TextAffinity::Downstream,
    }
}

fn text_box(bounds: parley::BoundingBox) -> TextBox {
    TextBox {
        x: bounds.x0 as f32,
        y: bounds.y0 as f32,
        width: (bounds.x1 - bounds.x0) as f32,
        height: (bounds.y1 - bounds.y0) as f32,
    }
}

/// The caret nearest a point.
pub fn hit(layout: &Layout<()>, text: &str, x: f32, y: f32) -> TextCaret {
    caret_of(text, Cursor::from_point(layout, x, y))
}

/// Where a caret draws, zero wide.
pub fn caret_box(layout: &Layout<()>, text: &str, caret: TextCaret) -> Result<TextBox, String> {
    Ok(text_box(cursor(layout, text, caret)?.geometry(layout, 0.0)))
}

/// The boxes a selection from `start` to `end` draws as, one or more per line it touches (bidi text can split a line's).
pub fn selection_boxes(
    layout: &Layout<()>,
    text: &str,
    start: u32,
    end: u32,
) -> Result<Vec<TextBox>, String> {
    let anchor = Cursor::from_byte_index(layout, byte_index(text, start)?, Affinity::Downstream);
    let focus = Cursor::from_byte_index(layout, byte_index(text, end)?, Affinity::Upstream);
    Ok(Selection::new(anchor, focus)
        .geometry(layout)
        .into_iter()
        .map(|(bounds, _)| text_box(bounds))
        .collect())
}

/// Where `motion` takes `caret`. `preferred_x` is where Up and Down aim on the next line: the x the caret had when vertical movement began, so passing through a short line doesn't drift it.
pub fn moved(
    layout: &Layout<()>,
    text: &str,
    caret: TextCaret,
    motion: TextMotion,
    preferred_x: f32,
) -> Result<TextCaret, String> {
    let from = cursor(layout, text, caret)?;
    let selection = Selection::from(from);
    let to = match motion {
        TextMotion::Left => selection.previous_visual(layout, false).focus(),
        TextMotion::Right => selection.next_visual(layout, false).focus(),
        TextMotion::WordLeft => selection.previous_visual_word(layout, false).focus(),
        TextMotion::WordRight => selection.next_visual_word(layout, false).focus(),
        TextMotion::LineStart => selection.line_start(layout, false).focus(),
        TextMotion::LineEnd => selection.line_end(layout, false).focus(),
        TextMotion::Up | TextMotion::Down => {
            let here = from.geometry(layout, 0.0);
            let line_height = here.y1 - here.y0;
            let middle = (here.y0 + here.y1) / 2.0;
            let target = if motion == TextMotion::Up {
                middle - line_height
            } else {
                middle + line_height
            };
            // Past the first or last line, the caret goes to the text's start or end, as editors do.
            if target < 0.0 {
                Cursor::from_byte_index(layout, 0, Affinity::Downstream)
            } else if target > f64::from(layout.height()) {
                Cursor::from_byte_index(layout, text.len(), Affinity::Upstream)
            } else {
                Cursor::from_point(layout, preferred_x, target as f32)
            }
        }
        // A deletion's end can be inside a cluster, where no caret goes, so these return the index as it is rather than snapped to a caret position.
        TextMotion::DeleteBackward => {
            let end = from.index();
            let start = match from.logical_clusters(layout)[0] {
                Some(cluster) if cluster.is_hard_line_break() || cluster.is_emoji() => {
                    cluster.text_range().start
                }
                Some(_) => text[..end]
                    .char_indices()
                    .next_back()
                    .map_or(end, |(start, _)| start),
                None => end,
            };
            return Ok(at_byte(text, start));
        }
        TextMotion::DeleteForward => {
            let end = match from.logical_clusters(layout)[1] {
                Some(cluster) => cluster.text_range().end,
                None => from.index(),
            };
            return Ok(at_byte(text, end));
        }
        TextMotion::WordBackward => from.previous_logical_word(layout),
        TextMotion::WordForward => from.next_logical_word(layout),
    };
    Ok(caret_of(text, to))
}

/// The word under a point, for a double click; a run of spaces or punctuation counts as one.
pub fn word_at(layout: &Layout<()>, text: &str, x: f32, y: f32) -> TextSpan {
    span(text, Selection::word_from_point(layout, x, y))
}

/// The laid-out line under a point, for a triple click.
pub fn line_at(layout: &Layout<()>, text: &str, x: f32, y: f32) -> TextSpan {
    span(text, Selection::line_from_point(layout, x, y))
}

fn span(text: &str, selection: Selection) -> TextSpan {
    let range = selection.text_range();
    TextSpan {
        start: utf16_index(text, range.start),
        end: utf16_index(text, range.end),
    }
}

/// The UTF-8 byte length of each grapheme cluster (user-perceived character) of `text`, in order: what assistive tech steps a caret by. Empty text has none.
pub fn grapheme_lengths(text: &str) -> Vec<usize> {
    let breaks: Vec<usize> = icu_segmenter::GraphemeClusterSegmenter::new()
        .segment_str(text)
        .collect();
    breaks.windows(2).map(|pair| pair[1] - pair[0]).collect()
}
