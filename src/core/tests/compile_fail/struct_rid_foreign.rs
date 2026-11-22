use buckminster_core::ffi::buckminster_struct;

// Spelled Rid, but not core's: the dump would record it as a handle it is not.
#[repr(transparent)]
struct Rid<M>(u64, std::marker::PhantomData<M>);

struct Marker;

#[buckminster_struct]
#[repr(C)]
struct Probe {
    handle: Rid<Marker>,
}

fn main() {}
