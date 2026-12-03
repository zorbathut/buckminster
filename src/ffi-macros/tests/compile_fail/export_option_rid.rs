use buckminster_ffi_macros::buckminster_export;

struct Rid<M>(std::marker::PhantomData<M>);

struct Marker;

struct MyErr;

#[buckminster_export]
fn probe(handle: Option<Rid<Marker>>) -> Result<(), MyErr> {
    let _ = handle;
    Ok(())
}

fn main() {}
