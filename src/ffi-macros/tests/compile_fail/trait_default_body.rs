use buckminster_ffi_macros::buckminster_trait;

struct MyErr;

#[buckminster_trait]
trait Probe {
    fn poke(&mut self, value: i32) -> Result<i32, MyErr> {
        Ok(value)
    }
}

fn main() {}
