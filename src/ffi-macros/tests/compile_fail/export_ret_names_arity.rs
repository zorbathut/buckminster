use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export(ret_names(a, b, c))]
fn probe() -> Result<(u32, u32), MyErr> {
    Ok((0, 0))
}

fn main() {}
