use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export(ret_names(value))]
fn probe() -> Result<(), MyErr> {
    Ok(())
}

fn main() {}
