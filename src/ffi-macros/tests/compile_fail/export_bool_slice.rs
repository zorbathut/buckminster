use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export]
fn probe(flags: &[bool]) -> Result<(), MyErr> {
    let _ = flags;
    Ok(())
}

fn main() {}
