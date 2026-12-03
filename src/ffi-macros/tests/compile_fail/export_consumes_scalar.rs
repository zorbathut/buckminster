use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export]
fn probe(#[buckminster(consumes)] count: u32) -> Result<(), MyErr> {
    let _ = count;
    Ok(())
}

fn main() {}
