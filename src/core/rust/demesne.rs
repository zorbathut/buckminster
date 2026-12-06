//! Demesne lifecycle across the FFI: the multi-instantiable unit of render residency (the render layer's device, resources and surfaces hang off it). Simulation is not a demesne concern. Handles are real RIDs, so stale and reused-slot handles fail loudly.

use std::any::{Any, TypeId};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::{Arc, LazyLock, Mutex};

use crate::ffi::{FfiCode, FfiError, buckminster_export, panic_message};
use crate::handle;
use crate::rid::{Rid, RidAllocator, RidError};

pub struct Demesne {
    // Set by a caught panic: every later op returns Poisoned except destroy, which must keep working because explicit destroy is the teardown-ordering guarantee.
    pub poisoned: bool,
    // Module crates' per-demesne state (the render layer's device and resources, core's FFI probes), at most one value per type, in insertion order. Type-erased because core cannot depend on the modules that downcast it; Send because the demesne is shared across threads and may drop on the destroying thread. A Vec, never a map, so teardown order (reverse insertion, see Drop) is a property of call order rather than of hashing.
    states: Vec<(TypeId, Box<dyn Any + Send>)>,
    // Set by destroy under this demesne's lock, so a with_demesne that resolved the Arc before removal but locks afterwards errors out instead of running.
    destroying: bool,
    #[cfg(test)]
    drop_probe: Option<std::sync::mpsc::Sender<std::thread::ThreadId>>,
}

impl Demesne {
    fn new() -> Demesne {
        Demesne {
            poisoned: false,
            states: Vec::new(),
            destroying: false,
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

// Arc<Mutex<Demesne>> so the registry lock covers only the Arc clone and each body runs under its own demesne's mutex: different demesnes run concurrently while one demesne's calls serialize.
//
// Statics never drop, so the allocator's leak report can't fire here.
//
// LazyLock because RidAllocator::new claims an allocator id at runtime, so it is not const.
static DEMESNES: LazyLock<Mutex<RidAllocator<handle::Demesne, Arc<Mutex<Demesne>>>>> =
    LazyLock::new(|| Mutex::new(RidAllocator::new("core::demesnes")));

fn invalid_handle_error(rid: Rid<handle::Demesne>, why: RidError) -> FfiError {
    let raw = rid.raw();
    FfiError::new(
        FfiCode::InvalidArgument,
        format!("invalid demesne handle {raw:#x}: {why}"),
    )
}

fn stale_handle_error(rid: Rid<handle::Demesne>) -> FfiError {
    let raw = rid.raw();
    FfiError::new(
        FfiCode::InvalidArgument,
        format!("invalid demesne handle {raw:#x}: stale, destroyed, or never created"),
    )
}

// Every demesne-scoped export goes through here. Locking is two-phase: the DEMESNES lock is held only to resolve the RID and clone the Arc, and the body runs under the demesne's own mutex. Invariant: the registry guard is never held while acquiring a demesne mutex (here and in destroy), which is what makes demesne_create safe to call from a body. A body must never lock a second demesne: two threads doing so crosswise is an ABBA deadlock, so cross-demesne calls stay banned until something brings an ordering rule.
//
// The body must not call into C# (callback rule 4) or re-enter this demesne's exports: the mutex is not reentrant, and every export's exit-drain may invoke the log sink. Exports that take no demesne lock (demesne_create, globals, logging) are safe from a body. So render work that calls out to C# happens before the lock or after release.
//
// catch_unwind runs inside the lock scope so a panic never unwinds through the MutexGuard and poisons the mutex; it marks the demesne poisoned and reports Panic instead.
//
// Global lock nestings, all safe because the RID allocator-id registry is a leaf (nothing is called under its lock; keep it that way): under the DEMESNES guard, destroy formats a mismatch RidError through it; under a demesne mutex, bodies construct RidAllocators (the RLL's child registries) and format RidErrors through it.
//
// The lock() expects fire if a panic escaped this containment. Allocator-id exhaustion in the LazyLock initializer reaches the same state by poisoning the LazyLock: every later deref panics into guard's outer catch_unwind and returns Panic. Degraded but loud, and it can't deadlock or alias state.
pub fn with_demesne<R>(
    rid: Rid<handle::Demesne>,
    body: impl FnOnce(&mut Demesne) -> Result<R, FfiError>,
) -> Result<R, FfiError> {
    let cell = {
        let demesnes = DEMESNES
            .lock()
            .expect("DEMESNES mutex poisoned: a panic escaped the demesne-scoped containment");
        match demesnes.get(rid) {
            Some(cell) => Arc::clone(cell),
            None => return Err(stale_handle_error(rid)),
        }
    };
    let mut demesne = cell
        .lock()
        .expect("demesne mutex poisoned: a panic escaped the demesne-scoped containment");
    if demesne.destroying {
        // Destroy won the race between our resolve and this lock.
        return Err(stale_handle_error(rid));
    }
    if demesne.poisoned {
        return Err(FfiError::new(
            FfiCode::Poisoned,
            "demesne is poisoned by an earlier panic; its state is suspect -- destroy it",
        ));
    }
    match catch_unwind(AssertUnwindSafe(|| body(&mut demesne))) {
        Ok(result) => result,
        Err(payload) => {
            demesne.poisoned = true;
            Err(FfiError::new(FfiCode::Panic, panic_message(&payload)))
        }
    }
}

/// Creates a demesne and returns its handle.
#[buckminster_export(ret_names(demesne))]
pub fn demesne_create() -> Result<Rid<handle::Demesne>, FfiError> {
    let rid = DEMESNES
        .lock()
        .expect("DEMESNES mutex poisoned: a panic escaped the demesne-scoped containment")
        .insert(Arc::new(Mutex::new(Demesne::new())));
    Ok(rid)
}

/// Destroys a demesne, waiting out any in-flight demesne-scoped call first. Works on poisoned demesnes too.
#[buckminster_export]
pub fn demesne_destroy(demesne: Rid<handle::Demesne>) -> Result<(), FfiError> {
    // Not with_demesne: destroy must work on poisoned demesnes, and remove gives the detailed RidError.
    let cell = {
        let mut demesnes = DEMESNES
            .lock()
            .expect("DEMESNES mutex poisoned: a panic escaped the demesne-scoped containment");
        match demesnes.remove(demesne) {
            Ok(cell) => cell,
            Err(why) => return Err(invalid_handle_error(demesne, why)),
        }
    };
    // Locking waits out any body in flight; the flag stops any body that resolved before the removal but locks after us.
    cell.lock()
        .expect("demesne mutex poisoned: a panic escaped the demesne-scoped containment")
        .destroying = true;
    // Late resolvers may briefly still hold Arc clones; spin them out so the payload drops here, on the destroying thread, which render teardown ordering relies on.
    let mut cell = cell;
    let mutex = loop {
        match Arc::try_unwrap(cell) {
            Ok(mutex) => break mutex,
            Err(shared) => {
                cell = shared;
                std::thread::yield_now();
            }
        }
    };
    drop(
        mutex
            .into_inner()
            .expect("demesne mutex poisoned: a panic escaped the demesne-scoped containment"),
    );
    Ok(())
}

// Wherever std can start threads: thread::spawn fails on single-threaded emscripten. Channel timeouts, never bare waits, so a regression fails instead of hanging.
#[cfg(test)]
#[cfg(any(not(target_os = "emscripten"), target_feature = "atomics"))]
mod tests {
    use std::sync::mpsc;
    use std::thread;
    use std::time::Duration;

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
        let a = ok(demesne_create(), "demesne A create failed");
        let b = ok(demesne_create(), "demesne B create failed");
        // Each body announces entry then waits for the other's, so both complete only if the bodies overlap.
        let (a_entered_tx, a_entered_rx) = mpsc::channel();
        let (b_entered_tx, b_entered_rx) = mpsc::channel();
        let thread_a = thread::spawn(move || {
            with_demesne(a, |_demesne| {
                a_entered_tx
                    .send(())
                    .expect("A's entry announcement had no receiver");
                b_entered_rx.recv_timeout(STEP_TIMEOUT).map_err(|_| FfiError::new(FfiCode::InvalidArgument, "demesne B's body never entered while A's was in flight: demesne bodies are serializing"))?;
                Ok(())
            })
        });
        let thread_b = thread::spawn(move || {
            with_demesne(b, |_demesne| {
                b_entered_tx
                    .send(())
                    .expect("B's entry announcement had no receiver");
                a_entered_rx.recv_timeout(STEP_TIMEOUT).map_err(|_| FfiError::new(FfiCode::InvalidArgument, "demesne A's body never entered while B's was in flight: demesne bodies are serializing"))?;
                Ok(())
            })
        });
        ok(thread_a.join().expect("thread A panicked"), "body A failed");
        ok(thread_b.join().expect("thread B panicked"), "body B failed");
        ok(demesne_destroy(a), "demesne A destroy failed");
        ok(demesne_destroy(b), "demesne B destroy failed");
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
    fn destroy_waits_out_in_flight_body_and_drops_on_destroying_thread() {
        // Inserted directly so the payload carries the drop probe (struct-update syntax can't move out of a Drop type).
        let (probe_tx, probe_rx) = mpsc::channel();
        let mut probed = Demesne::new();
        probed.drop_probe = Some(probe_tx);
        let rid = DEMESNES
            .lock()
            .unwrap()
            .insert(Arc::new(Mutex::new(probed)));
        let (entered_tx, entered_rx) = mpsc::channel();
        let (release_tx, release_rx) = mpsc::channel::<()>();
        let worker = thread::spawn(move || {
            with_demesne(rid, |_demesne| {
                entered_tx
                    .send(())
                    .expect("entry announcement had no receiver");
                release_rx
                    .recv_timeout(STEP_TIMEOUT)
                    .expect("release signal never arrived");
                Ok(())
            })
        });
        entered_rx
            .recv_timeout(STEP_TIMEOUT)
            .expect("the body never entered");
        let destroyer = thread::spawn(move || {
            ok(demesne_destroy(rid), "destroy failed");
            thread::current().id()
        });
        // Soft check: can false-pass under a slow scheduler, never false-fail.
        thread::sleep(Duration::from_millis(50));
        assert!(
            !destroyer.is_finished(),
            "destroy completed while a body was still in flight"
        );
        release_tx
            .send(())
            .expect("the body already exited before release");
        ok(
            worker.join().expect("worker thread panicked"),
            "in-flight body failed",
        );
        let destroyer_id = destroyer.join().expect("destroyer thread panicked");
        let drop_thread = probe_rx
            .recv_timeout(STEP_TIMEOUT)
            .expect("the payload never dropped");
        assert_eq!(
            drop_thread, destroyer_id,
            "the payload must drop on the destroying thread"
        );
    }

    #[buckminster_test_support::test]
    fn body_arriving_after_destroy_began_is_rejected() {
        // Sets the flag directly: the racing interleaving has no deterministic external trigger.
        let rid = DEMESNES
            .lock()
            .unwrap()
            .insert(Arc::new(Mutex::new(Demesne::new())));
        let cell = Arc::clone(DEMESNES.lock().unwrap().get(rid).expect("just inserted"));
        cell.lock().unwrap().destroying = true;
        let error = with_demesne(rid, |_demesne| Ok(()))
            .expect_err("a body must not run on a demesne being destroyed");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        assert!(
            error.message.contains("stale, destroyed, or never created"),
            "unexpected message: {}",
            error.message
        );
        // demesne_destroy's try_unwrap would spin forever against our live `cell` clone.
        cell.lock().unwrap().destroying = false;
        drop(cell);
        ok(demesne_destroy(rid), "cleanup destroy failed");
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
