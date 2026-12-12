//! buckminster-text: fonts, shaping, line breaking and glyph rasterization (ARCHITECTURE.md, `src/text`). The one object is a [`library::FontLibrary`], which any thread may use; measuring and positioning text are calls on it, so callers hold no per-paragraph native state.

pub mod editing;
pub mod handle;
pub mod library;

use buckminster_core::ffi::{FfiCode, FfiError, buckminster_export};
use buckminster_core::lock_class;
use buckminster_core::registry::{Affinity, RootRegistry};
use buckminster_core::rid::Rid;

use editing::{TextBox, TextCaret, TextMotion, TextSpan};
use library::{FontLibrary, Placement, TextAlign, TextGlyph, TextMetrics, TextRaster, TextStyle};

lock_class! { LOCK_FONT_LIBRARY }
lock_class! { LOCK_FONT_LIBRARY_REGISTRY: under [LOCK_FONT_LIBRARY] }

// Shared: fonts, shaping and rasterizing are CPU state behind the library's own lock, so any thread may measure text (a loading thread, a worker), and calls on one library take turns. What must stay on one thread is GPU state, which the library has none of.
static LIBRARIES: RootRegistry<handle::FontLibrary, FontLibrary> = RootRegistry::new(
    "font library",
    Affinity::Shared,
    "text::libraries",
    &LOCK_FONT_LIBRARY_REGISTRY,
    &LOCK_FONT_LIBRARY,
);

fn invalid(message: String) -> FfiError {
    FfiError::new(FfiCode::InvalidArgument, message)
}

/// Creates a font library holding the default font. Any thread may use it.
#[buckminster_export(ret_names(library))]
pub fn text_library_create() -> Result<Rid<handle::FontLibrary>, FfiError> {
    Ok(LIBRARIES.insert(FontLibrary::new()))
}

/// Destroys a font library, from any thread; a call another thread has in flight finishes first.
#[buckminster_export]
pub fn text_library_destroy(library: Rid<handle::FontLibrary>) -> Result<(), FfiError> {
    LIBRARIES.remove(library)
}

/// Registers a font file and returns its family's id in this library.
#[buckminster_export(ret_names(family))]
pub fn text_library_register(
    library: Rid<handle::FontLibrary>,
    data: &[u8],
) -> Result<u32, FfiError> {
    LIBRARIES.with(library, |library| library.register(data).map_err(invalid))
}

/// The family registered under a name, and whether there is one.
#[buckminster_export(ret_names(found, family))]
pub fn text_library_find(
    library: Rid<handle::FontLibrary>,
    name: &str,
) -> Result<(bool, u32), FfiError> {
    LIBRARIES.with(library, |library| {
        Ok(match library.find(name) {
            Some(family) => (true, family),
            None => (false, 0),
        })
    })
}

/// A paragraph's min-content and max-content widths.
#[buckminster_export(ret_names(min, max))]
pub fn text_measure(
    library: Rid<handle::FontLibrary>,
    text: &str,
    families: &[u32],
    text_style: &TextStyle,
) -> Result<(f32, f32), FfiError> {
    LIBRARIES.with(library, |library| {
        library.measure(text, families, text_style).map_err(invalid)
    })
}

/// A paragraph broken at width.
#[buckminster_export(ret_names(metrics))]
pub fn text_break(
    library: Rid<handle::FontLibrary>,
    text: &str,
    families: &[u32],
    text_style: &TextStyle,
    width: f32,
) -> Result<TextMetrics, FfiError> {
    LIBRARIES.with(library, |library| {
        library
            .break_at(text, families, text_style, width)
            .map_err(invalid)
    })
}

/// A paragraph broken at width and aligned, its glyphs written to glyphs; returns the glyph count, and writes nothing when that exceeds the buffer.
#[buckminster_export(ret_names(count))]
#[allow(clippy::too_many_arguments)]
pub fn text_glyphs(
    library: Rid<handle::FontLibrary>,
    text: &str,
    families: &[u32],
    text_style: &TextStyle,
    width: f32,
    align: TextAlign,
    rtl: bool,
    glyphs: &mut [TextGlyph],
) -> Result<u32, FfiError> {
    LIBRARIES.with(library, |library| {
        let count = library
            .glyphs(
                text,
                families,
                text_style,
                Placement { width, align, rtl },
                glyphs,
            )
            .map_err(invalid)?;
        Ok(count as u32)
    })
}

/// Rasterizes a glyph at size_px pixels per em, shifted right by subpixel quarter pixels, into pixels (one coverage byte each, row-major); writes nothing when it needs more room than pixels has.
#[buckminster_export(ret_names(raster))]
pub fn text_rasterize(
    library: Rid<handle::FontLibrary>,
    instance: u32,
    glyph: u32,
    size_px: f32,
    subpixel: u32,
    pixels: &mut [u8],
) -> Result<TextRaster, FfiError> {
    LIBRARIES.with(library, |library| {
        library
            .rasterize(instance, glyph, size_px, subpixel, pixels)
            .map_err(invalid)
    })
}

#[cfg(test)]
mod tests;

// The editing queries below measure the paragraph as `text_glyphs` places it, so their positions are where the text drew: the same text, families, style, width, alignment and direction place it the same way.

/// The caret nearest a point (logical units from the paragraph's top-left) in a placed paragraph.
#[buckminster_export(ret_names(caret))]
#[allow(clippy::too_many_arguments)]
pub fn text_hit(
    library: Rid<handle::FontLibrary>,
    text: &str,
    families: &[u32],
    text_style: &TextStyle,
    placement: &Placement,
    x: f32,
    y: f32,
) -> Result<TextCaret, FfiError> {
    LIBRARIES.with(library, |library| {
        let layout = library
            .placed(text, families, text_style, *placement)
            .map_err(invalid)?;
        Ok(editing::hit(layout, text, x, y))
    })
}

/// Where a caret draws in a placed paragraph, zero wide.
#[buckminster_export(ret_names(bounds))]
#[allow(clippy::too_many_arguments)]
pub fn text_caret_box(
    library: Rid<handle::FontLibrary>,
    text: &str,
    families: &[u32],
    text_style: &TextStyle,
    placement: &Placement,
    caret: &TextCaret,
) -> Result<TextBox, FfiError> {
    LIBRARIES.with(library, |library| {
        let layout = library
            .placed(text, families, text_style, *placement)
            .map_err(invalid)?;
        editing::caret_box(layout, text, *caret).map_err(invalid)
    })
}

/// The boxes a selection (UTF-16 indices, start to end) draws as in a placed paragraph, written to boxes; returns their count, and writes nothing when that exceeds the buffer. The selection crosses as one struct for the same reason Placement does.
#[buckminster_export(ret_names(count))]
#[allow(clippy::too_many_arguments)]
pub fn text_selection_boxes(
    library: Rid<handle::FontLibrary>,
    text: &str,
    families: &[u32],
    text_style: &TextStyle,
    placement: &Placement,
    selection: &TextSpan,
    boxes: &mut [TextBox],
) -> Result<u32, FfiError> {
    LIBRARIES.with(library, |library| {
        let layout = library
            .placed(text, families, text_style, *placement)
            .map_err(invalid)?;
        let found = editing::selection_boxes(layout, text, selection.start, selection.end)
            .map_err(invalid)?;
        if found.len() <= boxes.len() {
            boxes[..found.len()].copy_from_slice(&found);
        }
        Ok(found.len() as u32)
    })
}

/// Where an editing motion takes a caret in a placed paragraph; preferred_x is where Up and Down aim.
#[buckminster_export(ret_names(caret))]
#[allow(clippy::too_many_arguments)]
pub fn text_move(
    library: Rid<handle::FontLibrary>,
    text: &str,
    families: &[u32],
    text_style: &TextStyle,
    placement: &Placement,
    caret: &TextCaret,
    motion: TextMotion,
    preferred_x: f32,
) -> Result<TextCaret, FfiError> {
    LIBRARIES.with(library, |library| {
        let layout = library
            .placed(text, families, text_style, *placement)
            .map_err(invalid)?;
        editing::moved(layout, text, *caret, motion, preferred_x).map_err(invalid)
    })
}

/// The word under a point in a placed paragraph, for a double click, or (line) the laid-out line under it, for a triple click.
#[buckminster_export(ret_names(span))]
#[allow(clippy::too_many_arguments)]
pub fn text_span_at(
    library: Rid<handle::FontLibrary>,
    text: &str,
    families: &[u32],
    text_style: &TextStyle,
    placement: &Placement,
    x: f32,
    y: f32,
    line: bool,
) -> Result<TextSpan, FfiError> {
    LIBRARIES.with(library, |library| {
        let layout = library
            .placed(text, families, text_style, *placement)
            .map_err(invalid)?;
        Ok(if line {
            editing::line_at(layout, text, x, y)
        } else {
            editing::word_at(layout, text, x, y)
        })
    })
}
