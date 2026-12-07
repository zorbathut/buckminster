//! Root objects across the FFI: a registry of RID-addressed values, each with per-instance panic poisoning and refused re-entry, and an affinity its kind declares. A demesne is pinned to the thread that created it; a font library is shared by every thread. Any module's hand-written root binding (a root that isn't a demesne child) uses one.

use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, OnceLock};

use crate::ffi::{FfiCode, FfiError, panic_message};
use crate::rid::{Rid, RidAllocator, RidError};

/// Which threads may use a kind's values.
pub enum Affinity {
    /// Only the thread that created a value may call it or destroy it, with `why` appended to the refusal. For state that can't leave its thread (a WebGPU device can't leave the JS context that made it).
    Pinned { why: &'static str },
    /// Any thread may call or destroy a value; calls on one value take turns.
    Shared,
}

// A value and its poison flag. Set by a caught panic: every later call returns Poisoned except remove, which must keep working because explicit destroy is the teardown-ordering guarantee.
struct Slot<T> {
    poisoned: bool,
    value: T,
}

// A value's lock, and the thread inside it (0 for none), read before locking so a body calling back into its own value is refused rather than deadlocking.
struct Cell<T> {
    holder: AtomicU64,
    slot: Mutex<Slot<T>>,
}

// A value and the thread that created it. The value is behind an Arc so the registry lock covers only the Arc clone and each body runs under its own value's mutex, letting different values run concurrently.
struct Entry<T> {
    // The creating thread, as log records number threads (thread::current_thread_id).
    owner: u64,
    cell: Arc<Cell<T>>,
}

/// A process-wide registry of root values of one kind. It lives in a `static`, so it never drops and its allocator never reports leaks: a value nobody destroys lives until the process exits.
pub struct RootRegistry<M, T> {
    // What a value is called in errors ("demesne").
    kind: &'static str,
    affinity: Affinity,
    // The allocator's diagnostics name ("core::demesnes").
    allocator_name: &'static str,
    // OnceLock because RidAllocator::new claims an allocator id at runtime, so it is not const. If that panics (allocator-id exhaustion), the lock stays unset and the next call panics again into its export's guard: degraded but loud.
    entries: OnceLock<Mutex<RidAllocator<M, Entry<T>>>>,
}

impl<M, T> RootRegistry<M, T> {
    pub const fn new(
        kind: &'static str,
        affinity: Affinity,
        allocator_name: &'static str,
    ) -> RootRegistry<M, T> {
        RootRegistry {
            kind,
            affinity,
            allocator_name,
            entries: OnceLock::new(),
        }
    }

    fn entries(&self) -> std::sync::MutexGuard<'_, RidAllocator<M, Entry<T>>> {
        self.entries
            .get_or_init(|| Mutex::new(RidAllocator::new(self.allocator_name)))
            .lock()
            .unwrap_or_else(|_| {
                panic!(
                    "{} registry mutex poisoned: a panic escaped the {}-scoped containment",
                    self.kind, self.kind
                )
            })
    }

    // Refuses a pinned value's call from any thread but its owner; a shared value takes every thread.
    fn check_thread(&self, rid: Rid<M>, owner: u64) -> Result<(), FfiError> {
        let Affinity::Pinned { why } = self.affinity else {
            return Ok(());
        };
        let caller = crate::thread::current_thread_id();
        if owner == caller {
            return Ok(());
        }
        let raw = rid.raw();
        Err(FfiError::new(
            FfiCode::InvalidArgument,
            format!(
                "{} {raw:#x} was created on thread {owner} and is called here from thread {caller}: a {} is driven only by the thread that created it, on every platform, {why}",
                self.kind, self.kind
            ),
        ))
    }

    /// Registers a value, owned by the calling thread where the kind is pinned, and returns its handle.
    pub fn insert(&self, value: T) -> Rid<M> {
        self.entries().insert(Entry {
            owner: crate::thread::current_thread_id(),
            cell: Arc::new(Cell {
                holder: AtomicU64::new(0),
                slot: Mutex::new(Slot {
                    poisoned: false,
                    value,
                }),
            }),
        })
    }

    /// Runs body on the value, which is what makes the kind's thread rule, re-entry refusal and poisoning hold for every export without each remembering them. A shared value's calls from several threads take turns on its lock.
    ///
    /// Locking is two-phase: the registry lock is held only to resolve the RID, check the thread and clone the Arc, and the body runs under the value's own mutex. Invariant: the registry guard is never held while acquiring a value's mutex (here and in remove), which is what makes insert safe to call from a body. A body must never lock a second value of the same registry: two threads doing so crosswise is an ABBA deadlock, so such calls stay banned until something brings an ordering rule.
    ///
    /// The body must not call into C# (callback rule 4) or re-enter this value's exports: the mutex is not reentrant, and every export's exit-drain may invoke the log sink. So work that calls out to C# happens before the lock or after release.
    ///
    /// catch_unwind runs inside the lock scope so a panic never unwinds through the MutexGuard and poisons the mutex; it marks the value poisoned and reports Panic instead.
    ///
    /// Global lock nestings are safe because the RID allocator-id registry is a leaf (nothing is called under its lock; keep it that way): under the registry guard, remove formats a mismatch RidError through it; under a value's mutex, bodies may construct RidAllocators and format RidErrors through it.
    pub fn with<R>(
        &self,
        rid: Rid<M>,
        body: impl FnOnce(&mut T) -> Result<R, FfiError>,
    ) -> Result<R, FfiError> {
        let cell = {
            let entries = self.entries();
            match entries.get(rid) {
                Some(entry) => {
                    self.check_thread(rid, entry.owner)?;
                    Arc::clone(&entry.cell)
                }
                None => {
                    return Err(FfiError::new(
                        FfiCode::InvalidArgument,
                        format!(
                            "invalid {} handle {:#x}: stale, destroyed, or never created",
                            self.kind,
                            rid.raw()
                        ),
                    ));
                }
            }
        };
        // Only the thread inside the lock writes holder, so reading our own id here means this thread's body called back into its value, which would deadlock: refused instead. Another thread's id means wait our turn.
        let caller = crate::thread::current_thread_id();
        if cell.holder.load(Ordering::Acquire) == caller {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{} {:#x} was called from inside one of its own calls; a {}'s calls must not re-enter it",
                    self.kind,
                    rid.raw(),
                    self.kind
                ),
            ));
        }
        let mut slot = cell.slot.lock().unwrap_or_else(|_| {
            panic!(
                "{} mutex poisoned: a panic escaped the {}-scoped containment",
                self.kind, self.kind
            )
        });
        if slot.poisoned {
            return Err(FfiError::new(
                FfiCode::Poisoned,
                format!(
                    "{} is poisoned by an earlier panic; its state is suspect -- destroy it",
                    self.kind
                ),
            ));
        }
        cell.holder.store(caller, Ordering::Release);
        let result = match catch_unwind(AssertUnwindSafe(|| body(&mut slot.value))) {
            Ok(result) => result,
            Err(payload) => {
                slot.poisoned = true;
                Err(FfiError::new(FfiCode::Panic, panic_message(&payload)))
            }
        };
        cell.holder.store(0, Ordering::Release);
        result
    }

    /// Removes a value, from its owner thread where the kind is pinned. Works on poisoned values too. A pinned value drops here, on its own thread; a shared value drops once a call another thread has in flight finishes, on that thread.
    pub fn remove(&self, rid: Rid<M>) -> Result<(), FfiError> {
        // The thread is checked before removing, so a wrong-thread remove leaves the value working.
        let entry = {
            let mut entries = self.entries();
            if let Some(entry) = entries.get(rid) {
                self.check_thread(rid, entry.owner)?;
            }
            match entries.remove(rid) {
                Ok(entry) => entry,
                Err(why) => return Err(self.invalid_handle_error(rid, why)),
            }
        };
        if matches!(self.affinity, Affinity::Shared) {
            // Later calls find the handle stale; one already past the lookup holds a clone and finishes first.
            drop(entry.cell);
            return Ok(());
        }
        // Only the owner thread clones a pinned value's Arc, inside with, and this is that thread outside any body (a body removing its own value would re-enter it, which callback rule 4 bans): so no clone survives, and the value drops here, on the removing thread, which teardown ordering relies on.
        let cell = Arc::try_unwrap(entry.cell).unwrap_or_else(|_| panic!("{} {:#x} is still in use while its owner thread destroys it: a body re-entered its destroy", self.kind, rid.raw()));
        drop(cell.slot.into_inner().unwrap_or_else(|_| {
            panic!(
                "{} mutex poisoned: a panic escaped the {}-scoped containment",
                self.kind, self.kind
            )
        }));
        Ok(())
    }

    fn invalid_handle_error(&self, rid: Rid<M>, why: RidError) -> FfiError {
        FfiError::new(
            FfiCode::InvalidArgument,
            format!("invalid {} handle {:#x}: {why}", self.kind, rid.raw()),
        )
    }
}

// Wherever std can start threads: thread::spawn fails on single-threaded emscripten. Channel timeouts, never bare waits, so a regression fails instead of hanging. The pinned affinity's rules are tested through demesnes (demesne.rs).
#[cfg(test)]
#[cfg(any(not(target_os = "emscripten"), target_feature = "atomics"))]
mod tests {
    use std::sync::mpsc;
    use std::thread;
    use std::time::Duration;

    use super::*;

    const STEP_TIMEOUT: Duration = Duration::from_secs(10);

    struct TestShared;

    static SHARED: RootRegistry<TestShared, u32> =
        RootRegistry::new("test value", Affinity::Shared, "core::test_shared");

    // FfiError has no Debug impl, so Result::expect can't unwrap these.
    fn ok<T>(result: Result<T, FfiError>, what: &str) -> T {
        match result {
            Ok(value) => value,
            Err(error) => panic!("{what}: {}", error.message),
        }
    }

    #[buckminster_test_support::test]
    fn a_shared_value_is_called_and_destroyed_from_any_thread() {
        let rid = SHARED.insert(0);
        thread::spawn(move || {
            ok(
                SHARED.with(rid, |value| {
                    *value += 1;
                    Ok(())
                }),
                "another thread's call",
            );
            ok(SHARED.remove(rid), "another thread's destroy");
        })
        .join()
        .expect("the other thread panicked");
        let error = SHARED
            .with(rid, |_value| Ok(()))
            .expect_err("a destroyed value is gone");
        assert!(error.message.contains("stale"), "{}", error.message);
    }

    #[buckminster_test_support::test]
    fn a_shared_values_calls_from_two_threads_take_turns() {
        // The first thread's body holds the lock until the second has asked for it; the second then waits its turn rather than being refused.
        let rid = SHARED.insert(0);
        let (inside_tx, inside_rx) = mpsc::channel();
        let (release_tx, release_rx) = mpsc::channel::<()>();
        let first = thread::spawn(move || {
            SHARED.with(rid, |value| {
                inside_tx.send(()).expect("no receiver");
                release_rx
                    .recv_timeout(STEP_TIMEOUT)
                    .map_err(|_| FfiError::new(FfiCode::InvalidArgument, "never released"))?;
                *value += 1;
                Ok(())
            })
        });
        inside_rx
            .recv_timeout(STEP_TIMEOUT)
            .expect("the first body never entered");
        let second = thread::spawn(move || {
            SHARED.with(rid, |value| {
                *value += 10;
                Ok(*value)
            })
        });
        release_tx.send(()).expect("no receiver");
        ok(first.join().expect("first panicked"), "the first call");
        let total = ok(second.join().expect("second panicked"), "the second call");
        assert_eq!(total, 11, "the second call ran after the first");
        ok(SHARED.remove(rid), "destroy");
    }

    #[buckminster_test_support::test]
    fn a_shared_value_refuses_its_own_body_calling_back_in() {
        let rid = SHARED.insert(0);
        let inner = ok(
            SHARED.with(rid, |_value| Ok(SHARED.with(rid, |_value| Ok(())))),
            "the outer call",
        );
        let error = inner.expect_err("a body re-entering its own value is refused");
        assert!(error.message.contains("re-enter"), "{}", error.message);
        ok(SHARED.with(rid, |_value| Ok(())), "a later call");
        ok(SHARED.remove(rid), "destroy");
    }
}
