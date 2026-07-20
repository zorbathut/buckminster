use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export]
fn probe(value: &u32) -> Result<u32, MyErr> {
    Ok(*value)
}

fn main() {}
