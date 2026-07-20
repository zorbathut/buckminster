use buckminster_ffi_macros::buckminster_export;

struct Rid(u64);

struct MyErr;

#[buckminster_export]
fn probe(handles: &[Rid]) -> Result<(), MyErr> {
    let _ = handles;
    Ok(())
}

fn main() {}
