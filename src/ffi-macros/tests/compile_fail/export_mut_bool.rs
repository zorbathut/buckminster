use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export]
fn probe(flag: &mut bool) -> Result<(), MyErr> {
    let _ = flag;
    Ok(())
}

fn main() {}
