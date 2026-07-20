use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export(frobnicate)]
fn probe() -> Result<(), MyErr> {
    Ok(())
}

fn main() {}
