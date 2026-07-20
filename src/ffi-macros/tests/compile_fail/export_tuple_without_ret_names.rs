use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export]
fn probe() -> Result<(u32, u32), MyErr> {
    Ok((0, 0))
}

fn main() {}
