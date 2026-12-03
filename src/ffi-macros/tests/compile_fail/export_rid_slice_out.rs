use buckminster_ffi_macros::buckminster_export;

struct Rid<M>(std::marker::PhantomData<M>);

struct Marker;

struct MyErr;

#[buckminster_export]
fn probe(handles: &mut [Rid<Marker>]) -> Result<(), MyErr> {
    let _ = handles;
    Ok(())
}

fn main() {}
