use buckminster_ffi_macros::buckminster_descriptor;

struct DescList<'a, T>(&'a [T]);

#[buckminster_descriptor]
struct Settings<'a> {
    #[buckminster(default = 1)]
    items: DescList<'a, u32>,
}

fn main() {}
