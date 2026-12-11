//! buckminster-format-png-read: PNG files decoded into 8-bit RGBA (ARCHITECTURE.md, `src/format-png-read`).
//!
//! Every export is engine-free: a stateless function that never logs and touches no engine, demesne or registry, so data loading may decode with no engine running, on any thread, concurrently. A file that won't decode is an outcome the caller plans for, returned as data with a reason, never an FfiError.

use std::io::Cursor;

use buckminster_core::ffi::buckminster_export;
use png::{BitDepth, ColorType, Decoder, Reader, Transformations};

/// The longest side a decoded image may have, so a hostile or broken header can't ask for an allocation no machine has; 16384 squared RGBA8 pixels is 1 GiB, and the count fits a C# array.
const SIDE_MAX: u32 = 16384;

/// The size of the image a PNG file holds.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
struct Size {
    width: u32,
    height: u32,
}

/// Reads a file's header and checks that [`decode`] would take it: the reason it wouldn't, otherwise.
fn size(file: &[u8]) -> Result<Size, String> {
    let reader = open(file)?;
    let info = reader.info();
    Ok(Size {
        width: info.width,
        height: info.height,
    })
}

/// Decodes a file into `pixels`, which must hold exactly [`size`]'s width times height times 4 bytes: rows top to bottom, each pixel red, green, blue and alpha, straight alpha, the bytes the file encodes. Grey, palette and low bit depths are widened exactly and transparency chunks become alpha; colour-space chunks (gAMA, sRGB, iCCP, cHRM) are not applied.
fn decode(file: &[u8], pixels: &mut [u8]) -> Result<(), String> {
    let mut reader = open(file)?;
    let info = reader.info();
    let expected = info.width as usize * info.height as usize * 4;
    // The caller sizes the buffer from this file's header, so a mismatch is its bug, not the file's.
    assert_eq!(
        pixels.len(),
        expected,
        "pixel buffer is {} bytes, but a {}x{} image needs {expected}",
        pixels.len(),
        info.width,
        info.height
    );
    let (color, depth) = reader.output_color_type();
    assert_eq!(
        depth,
        BitDepth::Eight,
        "the expand transform outputs 8-bit samples"
    );
    match color {
        ColorType::Rgba => {
            reader
                .next_frame(pixels)
                .map_err(|error| error.to_string())?;
        }
        ColorType::GrayscaleAlpha => {
            let mut grey = vec![
                0u8;
                reader
                    .output_buffer_size()
                    .expect("the size was checked against SIDE_MAX")
            ];
            reader
                .next_frame(&mut grey)
                .map_err(|error| error.to_string())?;
            for (pixel, sample) in pixels.chunks_exact_mut(4).zip(grey.chunks_exact(2)) {
                pixel.copy_from_slice(&[sample[0], sample[0], sample[0], sample[1]]);
            }
        }
        other => {
            unreachable!("the expand and alpha transforms output RGBA or grey+alpha, not {other:?}")
        }
    }
    Ok(())
}

// Opens a file and checks everything decode depends on, so size and decode refuse the same files.
fn open(file: &[u8]) -> Result<Reader<Cursor<&[u8]>>, String> {
    let mut decoder = Decoder::new(Cursor::new(file));
    // EXPAND widens palettes, low bit depths and transparency chunks; ALPHA adds an opaque alpha where the file has none.
    decoder.set_transformations(Transformations::EXPAND | Transformations::ALPHA);
    let reader = decoder.read_info().map_err(|error| error.to_string())?;
    let info = reader.info();
    if info.bit_depth == BitDepth::Sixteen {
        return Err(
            "the file has 16-bit channels, which aren't supported; save it with 8-bit channels"
                .to_string(),
        );
    }
    if info.animation_control.is_some() {
        return Err(
            "the file is an animated PNG, which isn't supported; save it as a still image"
                .to_string(),
        );
    }
    if info.width > SIDE_MAX || info.height > SIDE_MAX {
        return Err(format!(
            "the image is {}x{}, larger than the {SIDE_MAX} pixels a side that's supported",
            info.width, info.height
        ));
    }
    Ok(reader)
}

// Writes a failure's reason when `message` can hold it, and returns its length either way, so the caller can retry with room.
fn report(reason: &str, message: &mut [u8]) -> u32 {
    let bytes = reason.as_bytes();
    if let Some(target) = message.get_mut(..bytes.len()) {
        target.copy_from_slice(bytes);
    }
    u32::try_from(bytes.len()).expect("a failure reason is short")
}

/// The size of the image in a PNG file, if `png_read_decode` would take the file. On failure, the reason is written to `message` when it fits, and its byte length returned either way.
#[buckminster_export(ret_names(ok, width, height, message_length))]
pub fn png_read_size(file: &[u8], message: &mut [u8]) -> (bool, u32, u32, u32) {
    match size(file) {
        Ok(size) => (true, size.width, size.height, 0),
        Err(reason) => (false, 0, 0, report(&reason, message)),
    }
}

/// Decodes a PNG file into `pixels`, sized by `png_read_size`: 8-bit RGBA, straight alpha, as encoded. On failure, the reason is written to `message` when it fits, and its byte length returned either way.
#[buckminster_export(ret_names(ok, message_length))]
pub fn png_read_decode(file: &[u8], pixels: &mut [u8], message: &mut [u8]) -> (bool, u32) {
    match decode(file, pixels) {
        Ok(()) => (true, 0),
        Err(reason) => (false, report(&reason, message)),
    }
}

#[cfg(test)]
mod tests;
