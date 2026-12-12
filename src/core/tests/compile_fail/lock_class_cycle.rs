use buckminster_core::lock_class;

// Each declared under the other: a cycle in the lock order, which a lock order exists to rule out.
lock_class! { FIRST: under [SECOND] }
lock_class! { SECOND: under [FIRST] }

fn main() {
    let _ = &FIRST;
}
