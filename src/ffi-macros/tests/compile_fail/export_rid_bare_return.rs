use buckminster_ffi_macros::buckminster_export;

struct Rid(u64);

struct MyErr;

#[buckminster_export]
fn probe() -> Result<Rid, MyErr> {
    Err(MyErr)
}

fn main() {}
