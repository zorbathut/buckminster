use buckminster_ffi_macros::buckminster_struct;

struct Rid<A, B>(std::marker::PhantomData<(A, B)>);

struct MarkerA;

struct MarkerB;

#[repr(C)]
#[buckminster_struct]
struct Probe {
    handle: Rid<MarkerA, MarkerB>,
}

fn main() {}
