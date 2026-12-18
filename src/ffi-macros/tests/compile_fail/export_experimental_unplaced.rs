use buckminster_ffi_macros::buckminster_export;

#[buckminster_export(experimental = "Probe")]
fn probe(count: u32) -> u32 {
    count
}

fn main() {}
