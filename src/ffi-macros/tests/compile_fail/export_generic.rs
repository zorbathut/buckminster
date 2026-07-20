use buckminster_ffi_macros::buckminster_export;

struct MyErr;

#[buckminster_export]
fn probe<T>(value: i32) -> Result<i32, MyErr> {
    Ok(value)
}

fn main() {}
