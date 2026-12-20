// A closed struct is built only through API its bindings add by hand, so it must be extended.
use buckminster_ffi_macros::buckminster_struct;

#[buckminster_struct(audience = "game", closed)]
#[repr(C)]
pub struct Tint {
    pub r: f32,
}

fn main() {}
