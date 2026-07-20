use buckminster_ffi_macros::buckminster_struct;

#[buckminster_struct]
#[repr(C)]
struct Probe {
    flag: bool,
}

fn main() {}
