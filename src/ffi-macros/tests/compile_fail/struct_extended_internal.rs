// An extended struct is game-facing API its bindings add to, so it must be public.
use buckminster_ffi_macros::buckminster_struct;

#[buckminster_struct(extended)]
#[repr(C)]
pub struct Tint {
    pub r: f32,
}

fn main() {}
