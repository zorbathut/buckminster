// Since enum-by-value params joined the vocabulary, a bare struct param is indistinguishable from an enum at the syntax level, so the fence moved into the type system: in a real crate this fails on the `Config: BuckminsterRepr` bound, whose on_unimplemented message says to pass the struct by reference. This sandbox has no buckminster-core dependency, so the pinned error is the earlier missing-crate resolution failure -- still loud, differently worded.
use buckminster_ffi_macros::buckminster_export;

struct Config {
    value: i32,
}

struct MyErr;

#[buckminster_export]
fn probe(config: Config) -> Result<i32, MyErr> {
    Ok(config.value)
}

fn main() {}
