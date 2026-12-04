use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export]
fn probe(#[buckminster(bytes_of)] data: &[u8]) -> Result<(), MyErr> {
    let _ = data;
    Ok(())
}

fn main() {}
