use buckminster_ffi_macros::buckminster_enum;

#[buckminster_enum]
#[repr(u32)]
enum Probe {
    A(u32),
}

fn main() {}
