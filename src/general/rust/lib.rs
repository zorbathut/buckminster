//! General's Rust half: value types used across modules that aren't kernel machinery, mirrored into the bindings: `Color`, and the vector and rect families (`vector.rs`); and the UTF-16 index conversions several modules share (`unicode.rs`).

pub mod unicode;
pub mod vector;

use buckminster_core::ffi::buckminster_struct;

/// A colour: linear RGBA on sRGB (Rec.709) primaries, as four finite floats. Values are unbounded in the scRGB convention: a channel above 1 is brighter than reference white (HDR), and a negative channel is a colour outside the sRGB gamut, so wide-gamut and HDR colours are exact; alpha is unbounded too, for data targets. Whether alpha is straight or premultiplied is up to the API taking the colour, which says which it expects. Bindings build one only through their named constructors, which say which space the numbers are in.
#[buckminster_struct(audience = "game", extended, closed)]
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Color {
    /// Red, linear.
    pub r: f32,
    /// Green, linear.
    pub g: f32,
    /// Blue, linear.
    pub b: f32,
    /// Alpha: coverage from 0 to 1 for colour, anything for data.
    pub a: f32,
}
