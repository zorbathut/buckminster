use buckminster_ffi_macros::buckminster_trait;

#[buckminster_trait]
trait Probe {
    fn poke(&mut self, value: i32) -> i32;
}

fn main() {}
