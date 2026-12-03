use buckminster_ffi_macros::buckminster_export;

struct Rid<M>(u64, core::marker::PhantomData<M>);
struct MyErr;
mod handle {
    pub struct Demesne;
    pub struct Part;
}

#[buckminster_export(on = Root, name = seal)]
fn probe(demesne: Rid<handle::Demesne>, #[buckminster(consumes)] part: Rid<handle::Part>) -> Result<(), MyErr> {
    let _ = (demesne, part);
    Ok(())
}

fn main() {}
