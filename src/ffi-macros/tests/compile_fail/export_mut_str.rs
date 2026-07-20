use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export]
fn probe(text: &mut str) -> Result<(), MyErr> {
    let _ = text;
    Ok(())
}

fn main() {}
