use buckminster_ffi_macros::buckminster_export;

struct Settings<'a>(&'a str);

struct MyErr;

#[buckminster_export]
fn probe(settings: Settings<'static>) -> Result<(), MyErr> {
    let _ = settings;
    Ok(())
}

fn main() {}
