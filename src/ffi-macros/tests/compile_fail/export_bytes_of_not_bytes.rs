use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export]
fn probe(#[buckminster(bytes_of)] values: &[u32]) -> Result<(), MyErr> {
    let _ = values;
    Ok(())
}

fn main() {}
