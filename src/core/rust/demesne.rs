//! Demesne lifecycle across the FFI: the multi-instantiable unit of render residency (device/resources/window attachments arrive with the render layer; the struct is deliberately near-empty until then -- what exists is the registry, the handles, and the per-instance poison containment). Simulation is further up the stack and is not a demesne concern. The handle crossing the FFI is a real RID from the registry's allocator, so stale and reused-slot handles fail loudly.

use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::{Arc, LazyLock, Mutex};

use crate::ffi::{FfiCode, FfiError, buckminster_export, panic_message};
use crate::handle;
use crate::rid::{Rid, RidAllocator, RidError};

pub struct Demesne {
    // Set when a panic was caught inside this demesne's scope: the state is suspect, so every subsequent op returns Poisoned -- except destroy, which must keep working (explicit destroy is the teardown-ordering guarantee the callback lifetime story leans on).
    pub poisoned: bool,
    // The render layer's per-demesne state: the device/resources residency this struct's doc promises. Type-erased because core cannot depend on the crate that defines the state (the RLL downcasts); Send because the payload is shared as Arc<Mutex<Demesne>> across threads and teardown may drop it on the destroying thread.
    pub render: Option<Box<dyn std::any::Any + Send>>,
    // Set by destroy under this demesne's own lock. A with_demesne that resolved the Arc before destroy removed the registry entry can still acquire the lock afterwards; this flag is what makes it error out instead of running a body on a destroyed demesne.
    destroying: bool,
    #[cfg(test)]
    drop_probe: Option<std::sync::mpsc::Sender<std::thread::ThreadId>>,
}

impl Demesne {
    fn new() -> Demesne {
        Demesne {
            poisoned: false,
            render: None,
            destroying: false,
            #[cfg(test)]
            drop_probe: None,
        }
    }
}

#[cfg(test)]
impl Drop for Demesne {
    fn drop(&mut self) {
        if let Some(probe) = &self.drop_probe {
            probe
                .send(std::thread::current().id())
                .expect("demesne drop probe has no receiver");
        }
    }
}

// The registry stores Arc<Mutex<Demesne>> so resolution and the body run under different locks: the registry guard is held only long enough to clone the Arc, and the body runs under the demesne's own mutex -- which is what lets different demesnes' bodies run concurrently (the threading promise) while one demesne's calls still serialize.
//
// Statics never drop, so the allocator's Drop leak report can't fire for this instance; demesne leak detection needs its own explicit check if it's ever wanted at process exit.
//
// RidAllocator::new claims an allocator id through the registry's lock, which is a runtime step, so it is not const and this static needs LazyLock to defer construction to first use.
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

// Every demesne-scoped export goes through here. Locking is two-phase: the DEMESNES registry lock is held only to resolve the RID and clone the Arc, then released; the body runs under this demesne's own mutex. The load-bearing invariant is that the registry guard is NEVER held while acquiring a demesne mutex (this function and destroy both release it first) -- which is also what makes demesne_create safe to call from a body: it takes only the registry lock, and no thread ever waits on a demesne while holding the registry. The body must never lock a SECOND demesne (two bodies calling into each other's demesnes from two threads is an ABBA deadlock that each thread's own rules would permit -- cross-demesne calls stay banned until something needs them and brings an ordering rule).
//
// The body runs while this demesne's lock is held: it must not invoke callbacks into C# (callback rule 4) and must not re-enter THIS demesne's exports -- the mutex is not reentrant, and every export's exit-drain is a potential log-sink invocation, so a sink calling back into this demesne is the rule-4 deadlock. Exports that take no demesne lock (demesne_create, the globals and logging surface) are safe to call from a body now that the registry lock is not held across it. This is the load-bearing constraint for render work: work that calls out to C# happens before the lock or after release.
//
// The inner catch_unwind runs INSIDE the demesne lock scope: a panic in the body never unwinds through the MutexGuard (which would poison this demesne's mutex and turn every later call into the containment-failure expect below); instead it marks the demesne poisoned and reports Panic through the normal rails.
//
// Nestings of global locks, enumerated -- all safe because the RID allocator-id registry is a leaf (nothing is called while its lock is held, so it can never wait on any other; keep it that way). Under the DEMESNES guard: the destroy path formatting a mismatch RidError resolves the owning allocator's name through it. Under a demesne's own mutex: bodies that construct RidAllocators (the RLL's per-demesne child registries at render-init) claim allocator ids through it, and bodies that format RidErrors (the object wrappers' handle-resolution failures) resolve names through it.
//
// The lock() expects fire if a panic escaped this containment. A second route to the same degraded state exists: allocator-id exhaustion inside the LazyLock initializer poisons the LazyLock itself, and every later deref then panics before reaching the expect at all. It then unwinds into guard's outer catch_unwind, so every subsequent demesne call returns Panic with this message (plus per-call stderr backtraces) -- degraded but loud, and it can't deadlock or alias state.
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
        // Destroy won the race between our registry resolve and this lock acquisition; the handle is dead.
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

/// The per-call access-check seam for object bindings: every child-object export calls this first inside its with_demesne body, before the child accessor and handle resolution, so a future wrong-thread or conformance failure reports as itself rather than as a stale handle. Empty by design until a policy exists -- thread-affinity checks and a stricter-than-necessary portability conformance mode (run the web backend's rules natively to catch violations before porting) attach here, and retrofitting a per-call hook after a dozen resource types exist is the expensive version.
pub fn object_access_check(_demesne: &Demesne, _export: &'static str) -> Result<(), FfiError> {
    Ok(())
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

/// Destroys a demesne, waiting out any in-flight demesne-scoped call first. Deliberately works on poisoned demesnes too -- explicit destroy is the teardown-ordering guarantee.
#[buckminster_export]
pub fn demesne_destroy(demesne: Rid<handle::Demesne>) -> Result<(), FfiError> {
    // Deliberately not with_demesne: destroy must work on poisoned demesnes, and remove gives the detailed RidError for the message.
    let cell = {
        let mut demesnes = DEMESNES
            .lock()
            .expect("DEMESNES mutex poisoned: a panic escaped the demesne-scoped containment");
        match demesnes.remove(demesne) {
            Ok(cell) => cell,
            Err(why) => return Err(invalid_handle_error(demesne, why)),
        }
    };
    // Acquiring the demesne's own lock waits out any body in flight; setting the flag under it stops any body that resolved before the removal but locks after us. From this point no body can start.
    cell.lock()
        .expect("demesne mutex poisoned: a panic escaped the demesne-scoped containment")
        .destroying = true;
    // Late resolvers may still hold Arc clones for the instructions between erroring out and dropping; spin them out so the payload provably drops HERE, on the destroying thread -- the teardown-ordering guarantee render resources will lean on.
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
    // Unwrapped out of the mutex so the payload's teardown runs right here on the destroying thread (an explicit drop() call trips clippy's drop_non_drop while the payload is still plain data).
    let _demesne = mutex
        .into_inner()
        .expect("demesne mutex poisoned: a panic escaped the demesne-scoped containment");
    Ok(())
}

// Native-only like rid.rs's concurrency coverage: the emscripten cells are single-threaded and thread::spawn fails there. Channel timeouts, never bare waits: a regression must fail with a message, not hang the suite.
#[cfg(test)]
#[cfg(not(target_os = "emscripten"))]
mod tests {
    use std::sync::mpsc;
    use std::thread;
    use std::time::Duration;

    use super::*;

    const STEP_TIMEOUT: Duration = Duration::from_secs(10);

    // FfiError carries no Debug impl (nothing ships a debug formatter for it), so Result::expect can't unwrap these.
    fn ok<T>(result: Result<T, FfiError>, what: &str) -> T {
        match result {
            Ok(value) => value,
            Err(error) => panic!("{what}: {}", error.message),
        }
    }

    #[test]
    fn bodies_of_different_demesnes_overlap() {
        let a = ok(demesne_create(), "demesne A create failed");
        let b = ok(demesne_create(), "demesne B create failed");
        // Each body announces entry and then waits for the other's announcement; both can only complete if neither body excludes the other, which is exactly the concurrent-demesnes promise.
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

    #[test]
    fn destroy_waits_out_in_flight_body_and_drops_on_destroying_thread() {
        // Inserted directly rather than via demesne_create so the payload carries the drop probe (field assignment: struct-update syntax can't move out of a Drop type).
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
        // Soft pre-assert: after a scheduling grace, destroy must still be blocked behind the in-flight body. Can false-pass under a slow scheduler, never false-fail.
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

    #[test]
    fn body_arriving_after_destroy_began_is_rejected() {
        // Drives the destroying flag directly: the racing interleaving (resolved before removal, locked after) has no deterministic external trigger.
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
        // Clean up without demesne_destroy: its try_unwrap wait would spin forever against our live `cell` clone.
        cell.lock().unwrap().destroying = false;
        drop(cell);
        ok(demesne_destroy(rid), "cleanup destroy failed");
    }
}

/// Permanent test-only export: panics inside the demesne scope, proving the per-instance poison mechanism against the shipped artifact (companions: buckminster_globals_test_panic for the global latch, buckminster_test_panic for bare containment).
#[buckminster_export]
fn demesne_test_panic(demesne: Rid<handle::Demesne>) -> Result<(), FfiError> {
    with_demesne(demesne, |_demesne| {
        panic!("deliberate panic for demesne poison testing")
    })
}

/// Permanent test-only export: logs two records then panics, proving the records-before-result guarantee against the shipped artifact -- the exit-drain must deliver both, in order, before the Panic code returns, and the demesne must be poisoned afterward.
#[buckminster_export]
fn demesne_test_log_then_panic(demesne: Rid<handle::Demesne>) -> Result<(), FfiError> {
    with_demesne(demesne, |_demesne| {
        log::error!("first record before the panic");
        log::error!("second record before the panic");
        panic!("deliberate panic after logging")
    })
}
