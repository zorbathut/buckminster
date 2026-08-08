use buckminster_ffi_macros::buckminster_struct;

struct Rid<M>(std::marker::PhantomData<M>);

struct Marker;

#[repr(C)]
#[buckminster_struct]
struct Probe {
    handle: Rid<Marker>,
}

fn main() {}
