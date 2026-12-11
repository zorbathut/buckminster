use super::{SIDE_MAX, Size, decode, png_read_decode, png_read_size, size};

// Fixtures of exact chunk layouts, written by tests/images/make_fixtures.py: committed files rather than encoded here, since the png crate's encoder needs more stack than a wasm test has.
macro_rules! fixture {
    ($name:literal) => {
        include_bytes!(concat!("../tests/images/", $name))
    };
}

fn decoded(file: &[u8]) -> Vec<u8> {
    let Size { width, height } = size(file).expect("size");
    let mut pixels = vec![0u8; width as usize * height as usize * 4];
    decode(file, &mut pixels).expect("decode");
    pixels
}

#[buckminster_test_support::test]
fn rgba_passes_through_unchanged() {
    let file = fixture!("rgba.png");
    assert_eq!(
        size(file),
        Ok(Size {
            width: 2,
            height: 1
        })
    );
    assert_eq!(decoded(file), [10, 20, 30, 0, 200, 100, 50, 128]);
}

#[buckminster_test_support::test]
fn rgb_gains_opaque_alpha() {
    assert_eq!(decoded(fixture!("rgb.png")), [1, 2, 3, 255, 4, 5, 6, 255]);
}

#[buckminster_test_support::test]
fn grey_alpha_widens_to_rgba() {
    assert_eq!(
        decoded(fixture!("grey-alpha.png")),
        [90, 90, 90, 255, 7, 7, 7, 33]
    );
}

// 1-bit grey scales 0 and 1 to 0 and 255; the transparency chunk's key grey becomes alpha 0.
#[buckminster_test_support::test]
fn grey_one_bit_with_key_widens_exactly() {
    assert_eq!(
        decoded(fixture!("grey-1bit-key.png")),
        [255, 255, 255, 255, 0, 0, 0, 0, 255, 255, 255, 255]
    );
}

// Godot's pong ball is a 2-bit palette file: indices pick palette entries, and a transparency chunk shorter than the palette leaves the rest opaque.
#[buckminster_test_support::test]
fn palette_two_bit_with_transparency_widens_exactly() {
    assert_eq!(
        decoded(fixture!("palette-2bit-trns.png")),
        [0, 0, 0, 0, 255, 0, 0, 128, 0, 255, 0, 255, 9, 8, 7, 255]
    );
}

#[buckminster_test_support::test]
fn palette_without_transparency_is_opaque() {
    assert_eq!(
        decoded(fixture!("palette-8bit.png")),
        [4, 5, 6, 255, 1, 2, 3, 255]
    );
}

#[buckminster_test_support::test]
fn sixteen_bit_is_refused() {
    assert!(
        size(fixture!("rgba-16bit.png"))
            .unwrap_err()
            .contains("16-bit")
    );
}

#[buckminster_test_support::test]
fn animated_is_refused() {
    assert!(
        size(fixture!("animated.png"))
            .unwrap_err()
            .contains("animated")
    );
}

#[buckminster_test_support::test]
fn oversized_is_refused() {
    assert!(
        size(fixture!("oversized.png"))
            .unwrap_err()
            .contains(&SIDE_MAX.to_string())
    );
}

#[buckminster_test_support::test]
fn not_a_png_is_refused() {
    assert!(size(b"GIF89a, not a PNG").is_err());
}

// The header reads fine, so the failure comes from the image data.
#[buckminster_test_support::test]
fn truncated_data_fails_decode() {
    let file = fixture!("rgba-8x8.png");
    let truncated = &file[..file.len() - 20];
    assert!(size(truncated).is_ok());
    let mut pixels = vec![0u8; 8 * 8 * 4];
    assert!(decode(truncated, &mut pixels).is_err());
}

// The header is whole, so size takes the file; the damaged image data fails the decode.
#[buckminster_test_support::test]
fn damaged_image_data_fails_decode_not_size() {
    let mut file = fixture!("rgba-8x8.png").to_vec();
    let data = file
        .windows(4)
        .position(|window| window == b"IDAT")
        .expect("an IDAT chunk")
        + 4;
    file[data + 4] ^= 0xFF;
    assert!(size(&file).is_ok());
    let mut pixels = vec![0u8; 8 * 8 * 4];
    assert!(decode(&file, &mut pixels).is_err());
}

#[buckminster_test_support::test]
fn export_reports_length_even_without_room() {
    let mut small = [0u8; 4];
    let (ok, _, _, length) = png_read_size(b"nope", &mut small);
    assert!(!ok);
    assert!(length as usize > small.len());
    assert_eq!(small, [0; 4]);
    let mut room = vec![0u8; length as usize];
    let (_, _, _, again) = png_read_size(b"nope", &mut room);
    assert_eq!(again, length);
    assert!(!String::from_utf8(room).expect("utf-8").is_empty());
    let mut pixels = [0u8; 0];
    assert!(!png_read_decode(b"nope", &mut pixels, &mut small).0);
}
