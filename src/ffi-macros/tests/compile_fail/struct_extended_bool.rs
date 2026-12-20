// Bindings mirror a bool field as a settable property over a byte, which a closed type can't hold.
use buckminster_ffi_macros::buckminster_struct;

#[buckminster_struct(audience = "game", extended)]
#[repr(C)]
pub struct Tint {
    pub r: f32,
    pub visible: bool,
}

fn main() {}
