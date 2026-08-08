use buckminster_ffi_macros::buckminster_export;

struct Rid<A, B>(std::marker::PhantomData<(A, B)>);

struct MarkerA;

struct MarkerB;

struct MyErr;

#[buckminster_export]
fn probe(handle: Rid<MarkerA, MarkerB>) -> Result<(), MyErr> {
    let _ = handle;
    Ok(())
}

fn main() {}
