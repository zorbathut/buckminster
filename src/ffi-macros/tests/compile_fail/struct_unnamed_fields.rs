use buckminster_ffi_macros::buckminster_struct;

#[buckminster_struct]
#[repr(C)]
struct Probe(u32, u32);

fn main() {}
