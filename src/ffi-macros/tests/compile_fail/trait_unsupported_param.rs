use buckminster_ffi_macros::buckminster_trait;

struct MyErr;

#[buckminster_trait]
trait Probe {
    fn poke(&mut self, buf: &mut [u8]) -> Result<(), MyErr>;
}

fn main() {}
