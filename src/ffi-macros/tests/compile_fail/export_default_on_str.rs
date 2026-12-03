use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export]
fn probe(#[buckminster(default = 1)] name: &str) -> Result<(), MyErr> {
    let _ = name;
    Ok(())
}

fn main() {}
