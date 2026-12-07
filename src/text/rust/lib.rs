//! buckminster-text: fonts, shaping, line breaking and glyph rasterization (ARCHITECTURE.md, `src/text`). The one object is a [`library::FontLibrary`], which any thread may use; measuring and positioning text are calls on it, so callers hold no per-paragraph native state.

pub mod handle;
pub mod library;

use buckminster_core::ffi::{FfiCode, FfiError, buckminster_export};
use buckminster_core::registry::{Affinity, RootRegistry};
use buckminster_core::rid::Rid;

use library::{FontLibrary, Placement, TextAlign, TextGlyph, TextMetrics, TextRaster, TextStyle};

// Shared: fonts, shaping and rasterizing are CPU state behind the library's own lock, so any thread may measure text (a loading thread, a worker), and calls on one library take turns. What must stay on one thread is GPU state, which the library has none of.
static LIBRARIES: RootRegistry<handle::FontLibrary, FontLibrary> =
    RootRegistry::new("font library", Affinity::Shared, "text::libraries");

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
