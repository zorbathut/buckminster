//! Demesne lifecycle across the FFI: the multi-instantiable unit of render residency (the render layer's device, resources and surfaces hang off it). Simulation is not a demesne concern. Handles are real RIDs, so stale and reused-slot handles fail loudly.

use std::any::{Any, TypeId};

use crate::ffi::{FfiCode, FfiError, buckminster_export};
use crate::handle;
use crate::lock_class;
use crate::registry::{Affinity, RootRegistry};
use crate::rid::Rid;

pub struct Demesne {
    // Module crates' per-demesne state (the render layer's device and resources, core's FFI probes), at most one value per type, in insertion order. Type-erased because core cannot depend on the modules that downcast it; Send because the registry holding every demesne is shared across threads. A Vec, never a map, so teardown order (reverse insertion, see Drop) is a property of call order rather than of hashing.
    states: Vec<(TypeId, Box<dyn Any + Send>)>,
    #[cfg(test)]
    drop_probe: Option<std::sync::mpsc::Sender<std::thread::ThreadId>>,
}

impl Demesne {
    fn new() -> Demesne {
        Demesne {
            states: Vec::new(),
            #[cfg(test)]
            drop_probe: None,
        }
    }
}

impl Demesne {
    /// This demesne's state of type `T`, if a module inserted one.
    pub fn state<T: Any + Send>(&self) -> Option<&T> {
        self.states
            .iter()
            .find(|(id, _)| *id == TypeId::of::<T>())
            .map(|(_, state)| {
                state
                    .downcast_ref::<T>()
                    .expect("a demesne state slot holds the type its TypeId names")
            })
    }

    /// This demesne's state of type `T`, mutably, if a module inserted one.
    pub fn state_mut<T: Any + Send>(&mut self) -> Option<&mut T> {
        self.states
            .iter_mut()
            .find(|(id, _)| *id == TypeId::of::<T>())
            .map(|(_, state)| {
                state
                    .downcast_mut::<T>()
                    .expect("a demesne state slot holds the type its TypeId names")
            })
    }

    /// Attaches a module's state. One value per type: a second insert of the same type is a module bug, so it panics (poisoning the demesne) rather than replacing state other handles still point into.
    pub fn insert_state<T: Any + Send>(&mut self, state: T) {
        assert!(
            self.state::<T>().is_none(),
            "demesne state {} inserted twice; a module attaches its state once",
            std::any::type_name::<T>()
        );
        self.states.push((TypeId::of::<T>(), Box::new(state)));
    }
}

// Module states drop in reverse insertion order, so a module whose state was attached later (and may hold handles into an earlier one's) tears down first. Ordering within a module is that module's own state type's job.
impl Drop for Demesne {
    fn drop(&mut self) {
        while let Some(state) = self.states.pop() {
            drop(state);
        }
        #[cfg(test)]
        if let Some(probe) = &self.drop_probe {
            probe
                .send(std::thread::current().id())
                .expect("demesne drop probe has no receiver");
        }
    }
}

lock_class! {
    /// A demesne's own lock, held across each demesne-scoped export's body.
    pub LOCK_DEMESNE
}
lock_class! {
    /// The demesne registry's lock: taken only to resolve, insert or remove a handle, and under a demesne's lock when a body creates or destroys another.
    pub LOCK_DEMESNE_REGISTRY: under [LOCK_DEMESNE]
}

// Every host holds a demesne to its creating thread, though only the web needs it (a WebGPU device can't leave the JS context that made it), so a game that would break on the web breaks on desktop first.
static DEMESNES: RootRegistry<handle::Demesne, Demesne> = RootRegistry::new(
    "demesne",
    Affinity::Pinned {
        why: "since on the web its render device can't leave that thread. On desktop this rule could be relaxed; if you need that, contact the Buckminster developers.",
    },
    "core::demesnes",
    &LOCK_DEMESNE_REGISTRY,
    &LOCK_DEMESNE,
);

/// Runs body on a demesne: every demesne-scoped export goes through here, so the owner-thread rule, re-entry refusal and panic poisoning hold for each (RootRegistry::with). Under a demesne's mutex, bodies construct RidAllocators (the RLL's child registries) and format RidErrors through the allocator-id registry, which is a leaf.
#[track_caller]
pub fn with_demesne<R>(
    rid: Rid<handle::Demesne>,
    body: impl FnOnce(&mut Demesne) -> Result<R, FfiError>,
) -> Result<R, FfiError> {
    DEMESNES.with(rid, body)
}

/// The demesnes the calling thread created and hasn't destroyed.
#[track_caller]
pub fn demesnes_owned_here() -> Vec<Rid<handle::Demesne>> {
    DEMESNES.owned_here()
}

/// Creates a demesne owned by the calling thread, the only thread that may use it, and returns its handle.
#[buckminster_export(ret_names(demesne))]
pub fn demesne_create() -> Result<Rid<handle::Demesne>, FfiError> {
    Ok(DEMESNES.insert(Demesne::new()))
}

/// Destroys a demesne, from the thread that created it. Works on poisoned demesnes too.
#[buckminster_export]
pub fn demesne_destroy(demesne: Rid<handle::Demesne>) -> Result<(), FfiError> {
    // The payload drops here, on the destroying thread, which render teardown ordering relies on.
    DEMESNES.remove(demesne)
}

// Wherever std can start threads: thread::spawn fails on single-threaded emscripten. Channel timeouts, never bare waits, so a regression fails instead of hanging.
#[cfg(test)]
#[cfg(any(not(target_os = "emscripten"), target_feature = "atomics"))]
#[expect(
    clippy::disallowed_types,
    reason = "the drop-order log is fixture data, never taken under an engine lock"
)]
mod tests {
    use std::sync::mpsc;
    use std::thread;
    use std::time::Duration;

    use std::panic::{AssertUnwindSafe, catch_unwind};
    use std::sync::{Arc, Mutex};

    use super::*;

    const STEP_TIMEOUT: Duration = Duration::from_secs(10);

    // FfiError has no Debug impl, so Result::expect can't unwrap these.
    fn ok<T>(result: Result<T, FfiError>, what: &str) -> T {
        match result {
            Ok(value) => value,
            Err(error) => panic!("{what}: {}", error.message),
        }
    }

    #[buckminster_test_support::test]
    fn bodies_of_different_demesnes_overlap() {
        // Each body announces entry then waits for the other's, so both complete only if the bodies overlap. Each thread creates its own demesne, the only thread that may drive it.
        let (a_entered_tx, a_entered_rx) = mpsc::channel();
        let (b_entered_tx, b_entered_rx) = mpsc::channel();
        let thread_a = thread::spawn(move || {
            let a = ok(demesne_create(), "demesne A create failed");
            with_demesne(a, |_demesne| {
                a_entered_tx
                    .send(())
                    .expect("A's entry announcement had no receiver");
                b_entered_rx.recv_timeout(STEP_TIMEOUT).map_err(|_| FfiError::new(FfiCode::InvalidArgument, "demesne B's body never entered while A's was in flight: demesne bodies are serializing"))?;
                Ok(())
            })?;
            demesne_destroy(a)
        });
        let thread_b = thread::spawn(move || {
            let b = ok(demesne_create(), "demesne B create failed");
            with_demesne(b, |_demesne| {
                b_entered_tx
                    .send(())
                    .expect("B's entry announcement had no receiver");
                a_entered_rx.recv_timeout(STEP_TIMEOUT).map_err(|_| FfiError::new(FfiCode::InvalidArgument, "demesne A's body never entered while B's was in flight: demesne bodies are serializing"))?;
                Ok(())
            })?;
            demesne_destroy(b)
        });
        ok(
            thread_a.join().expect("thread A panicked"),
            "demesne A failed",
        );
        ok(
            thread_b.join().expect("thread B panicked"),
            "demesne B failed",
        );
    }

    // Records its label into a shared log when dropped, to observe teardown order.
    struct DropOrder {
        label: &'static str,
        log: Arc<Mutex<Vec<&'static str>>>,
    }

    impl Drop for DropOrder {
        fn drop(&mut self) {
            self.log.lock().unwrap().push(self.label);
        }
    }

    struct TestStateFirst(DropOrder);
    struct TestStateSecond(DropOrder);

    #[buckminster_test_support::test]
    fn states_are_typed_and_drop_in_reverse_insertion_order() {
        let log = Arc::new(Mutex::new(Vec::new()));
        let mut demesne = Demesne::new();
        assert!(demesne.state::<TestStateFirst>().is_none());
        demesne.insert_state(TestStateFirst(DropOrder {
            label: "first",
            log: Arc::clone(&log),
        }));
        demesne.insert_state(TestStateSecond(DropOrder {
            label: "second",
            log: Arc::clone(&log),
        }));
        assert_eq!(
            demesne
                .state::<TestStateFirst>()
                .expect("inserted above")
                .0
                .label,
            "first"
        );
        demesne
            .state_mut::<TestStateSecond>()
            .expect("inserted above")
            .0
            .label = "second, mutated";
        drop(demesne);
        assert_eq!(*log.lock().unwrap(), vec!["second, mutated", "first"]);
    }

    #[buckminster_test_support::test]
    fn inserting_a_state_type_twice_panics() {
        let log = Arc::new(Mutex::new(Vec::new()));
        let mut demesne = Demesne::new();
        demesne.insert_state(TestStateFirst(DropOrder {
            label: "first",
            log: Arc::clone(&log),
        }));
        let result = catch_unwind(AssertUnwindSafe(|| {
            demesne.insert_state(TestStateFirst(DropOrder {
                label: "again",
                log: Arc::clone(&log),
            }));
        }));
        assert!(result.is_err(), "a second insert of one type must panic");
    }

    #[buckminster_test_support::test]
    fn calls_from_another_thread_are_refused_naming_both_threads() {
        let rid = ok(demesne_create(), "create failed");
        let owner = crate::thread::current_thread_id();
        let (body_error, destroy_error, caller) = thread::spawn(move || {
            let body = with_demesne(rid, |_demesne| Ok(()))
                .expect_err("a body must not run on another thread's demesne");
            let destroy =
                demesne_destroy(rid).expect_err("another thread must not destroy the demesne");
            (body, destroy, crate::thread::current_thread_id())
        })
        .join()
        .expect("the calling thread panicked");
        for error in [body_error, destroy_error] {
            assert_eq!(error.code, FfiCode::InvalidArgument);
            assert!(
                error.message.contains(&format!("thread {owner}"))
                    && error.message.contains(&format!("thread {caller}")),
                "the refusal names neither thread: {}",
                error.message
            );
        }
        // Refused calls leave the demesne working for its owner.
        ok(
            with_demesne(rid, |_demesne| Ok(())),
            "the owner's body failed after the refusals",
        );
        ok(demesne_destroy(rid), "the owner's destroy failed");
    }

    #[buckminster_test_support::test]
    fn destroy_drops_the_payload_on_the_destroying_thread() {
        // Inserted directly so the payload carries the drop probe (struct-update syntax can't move out of a Drop type).
        let (probe_tx, probe_rx) = mpsc::channel();
        let mut probed = Demesne::new();
        probed.drop_probe = Some(probe_tx);
        let rid = DEMESNES.insert(probed);
        ok(demesne_destroy(rid), "destroy failed");
        let drop_thread = probe_rx
            .recv_timeout(STEP_TIMEOUT)
            .expect("the payload never dropped");
        assert_eq!(drop_thread, thread::current().id());
    }
}

/// Permanent test-only export: panics inside the demesne scope, proving per-instance poisoning.
#[buckminster_export]
fn demesne_test_panic(demesne: Rid<handle::Demesne>) -> Result<(), FfiError> {
    with_demesne(demesne, |_demesne| {
        panic!("deliberate panic for demesne poison testing")
    })
}

/// Permanent test-only export: logs two records then panics, proving the exit-drain delivers both, in order, before the Panic code returns.
#[buckminster_export]
fn demesne_test_log_then_panic(demesne: Rid<handle::Demesne>) -> Result<(), FfiError> {
    with_demesne(demesne, |_demesne| {
        log::error!("first record before the panic");
        log::error!("second record before the panic");
        panic!("deliberate panic after logging")
    })
}

/// Permanent test-only export: returns an External fault from inside the demesne scope, proving a dependency's fault reports without poisoning the demesne.
#[buckminster_export]
fn demesne_test_external_fault(demesne: Rid<handle::Demesne>) -> Result<(), FfiError> {
    with_demesne(demesne, |_demesne| {
        Err(FfiError::new(
            FfiCode::External,
            "deliberate external fault for attribution testing",
        ))
    })
}
