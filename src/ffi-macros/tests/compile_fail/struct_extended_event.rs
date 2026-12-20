// An event payload is built by its producer, never through hand-written API, so it can't be extended.
use buckminster_ffi_macros::buckminster_struct;

#[buckminster_struct(audience = "game", event, extended)]
#[repr(C)]
pub struct EventTint {
    pub r: f32,
}

fn main() {}
