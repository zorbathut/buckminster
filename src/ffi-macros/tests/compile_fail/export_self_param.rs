use buckminster_ffi_macros::buckminster_export;

#[buckminster_export]
fn probe(self) -> Result<(), ()> {
    Ok(())
}

fn main() {}
