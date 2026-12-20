// An audience is named by its lowercase word, as tools/lib/audiences.py lists it.
use buckminster_ffi_macros::buckminster_struct;

#[buckminster_struct(audience = "Game")]
#[repr(C)]
pub struct Tint {
    pub r: f32,
}

fn main() {}
