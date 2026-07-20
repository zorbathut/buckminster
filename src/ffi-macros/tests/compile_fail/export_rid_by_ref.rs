use buckminster_ffi_macros::buckminster_export;

struct Rid(u64);

struct MyErr;

#[buckminster_export]
fn probe(engine: &Rid) -> Result<(), MyErr> {
    let _ = engine;
    Ok(())
}

fn main() {}
