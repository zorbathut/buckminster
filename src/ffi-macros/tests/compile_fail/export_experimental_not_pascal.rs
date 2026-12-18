use buckminster_ffi_macros::buckminster_export;

struct Rid<M>(u64, core::marker::PhantomData<M>);
mod handle {
    pub struct Demesne;
}

#[buckminster_export(on = Root, name = next, experimental = "probe")]
fn probe(demesne: Rid<handle::Demesne>, count: u32) -> u32 {
    let _ = demesne;
    count
}

fn main() {}
