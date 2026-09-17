use buckminster_ffi_macros::buckminster_enum;

#[buckminster_enum(flags)]
#[repr(u32)]
enum Probe {
    Low = 1,
    Both = 3,
}

fn main() {}
