//! The engine's names for threads, and binding a process-wide piece of state to one of them.

use std::cell::Cell;
use std::sync::atomic::{AtomicU64, Ordering};

use crate::ffi::{FfiCode, FfiError};

// 0 is never assigned; it reads as an unknown thread, and as an unclaimed ThreadOwner.
static THREAD_COUNTER: AtomicU64 = AtomicU64::new(1);

thread_local! {
    static THREAD_ID: Cell<u64> = const { Cell::new(0) };
}

/// This thread's engine number, assigned on first ask and never reused: what log records and wrong-thread errors call a thread. A counter rather than std's ThreadId, whose number is unstable.
pub fn current_thread_id() -> u64 {
    THREAD_ID.with(|slot| {
        let mut id = slot.get();
        if id == 0 {
            id = THREAD_COUNTER.fetch_add(1, Ordering::Relaxed);
            slot.set(id);
        }
        id
    })
}

/// Binds a process-wide piece of state to the first thread that uses it, such as a host's platform layer, whose windows and events live on one thread: a call from any other thread is refused by name instead of quietly reaching state that isn't its.
pub struct ThreadOwner {
    // The owning thread's current_thread_id, or 0 before the first use.
    owner: AtomicU64,
}

impl ThreadOwner {
    pub const fn new() -> ThreadOwner {
        ThreadOwner {
            owner: AtomicU64::new(0),
        }
    }

    /// Claims the state for this thread on the first call; on later ones, succeeds on that thread and refuses any other, with an error naming `what` and both threads.
    pub fn claim_or_verify(&self, what: &str) -> Result<(), FfiError> {
        let caller = current_thread_id();
        match self
            .owner
            .compare_exchange(0, caller, Ordering::Relaxed, Ordering::Relaxed)
        {
            Ok(_) => Ok(()),
            Err(owner) if owner == caller => Ok(()),
            Err(owner) => Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{what} is bound to thread {owner}, which used it first, and is called here from thread {caller}: all its calls must come from that thread"
                ),
            )),
        }
    }
}

impl Default for ThreadOwner {
    fn default() -> ThreadOwner {
        ThreadOwner::new()
    }
}

#[cfg(test)]
#[cfg(any(not(target_os = "emscripten"), target_feature = "atomics"))]
mod tests {
    use super::*;

    #[buckminster_test_support::test]
    fn an_owner_admits_its_first_thread_and_refuses_others_by_name() {
        let owner = ThreadOwner::new();
        owner
            .claim_or_verify("the probe")
            .expect("the first call claims");
        owner
            .claim_or_verify("the probe")
            .expect("the owner calls again");
        let first = current_thread_id();
        let (error, other) = std::thread::spawn(move || {
            (
                owner
                    .claim_or_verify("the probe")
                    .expect_err("another thread is refused"),
                current_thread_id(),
            )
        })
        .join()
        .expect("the other thread panicked");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        assert!(
            error.message.contains("the probe")
                && error.message.contains(&format!("thread {first}"))
                && error.message.contains(&format!("thread {other}")),
            "{}",
            error.message
        );
    }
}
