//! Demesne lifecycle across the FFI: the multi-instantiable unit of render residency (device/resources/window attachments arrive with the render layer; the struct is deliberately near-empty until then -- what exists is the registry, the handles, and the per-instance poison containment). Simulation is further up the stack and is not a demesne concern. The handle crossing the FFI is a real RID from the registry's allocator, so stale and reused-slot handles fail loudly.

use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::{LazyLock, Mutex};

use crate::ffi::{FfiCode, FfiError, buckminster_export, panic_message};
use crate::handle;
use crate::rid::{Rid, RidAllocator, RidError};

pub struct Demesne {
    // Set when a panic was caught inside this demesne's scope: the state is suspect, so every subsequent op returns Poisoned -- except destroy, which must keep working (explicit destroy is the teardown-ordering guarantee the callback lifetime story leans on).
    pub poisoned: bool,
}

// Statics never drop, so the allocator's Drop leak report can't fire for this instance; demesne leak detection needs its own explicit check if it's ever wanted at process exit.
//
// RidAllocator::new claims a tag through the registry's lock, which is a runtime step, so it is not const and this static needs LazyLock to defer construction to first use.
static DEMESNES: LazyLock<Mutex<RidAllocator<handle::Demesne, Demesne>>> =
    LazyLock::new(|| Mutex::new(RidAllocator::new("core::demesnes")));

fn invalid_handle_error(rid: Rid<handle::Demesne>, why: RidError) -> FfiError {
    let raw = rid.raw();
    FfiError::new(
        FfiCode::InvalidArgument,
        format!("invalid demesne handle {raw:#x}: {why}"),
    )
}

// Every demesne-scoped export goes through here. The inner catch_unwind runs INSIDE the lock scope: a panic in the body never unwinds through the MutexGuard (which would poison the std mutex and brick every later DEMESNES.lock() in the process, destroy included); instead it marks this one demesne poisoned and reports Panic through the normal rails.
//
// The body runs while the DEMESNES lock is held: it must not invoke callbacks into C# (callback rule 4) and must not re-enter ANY buckminster_* export -- not just demesne-scoped ones, because every export's exit-drain is a potential log-sink invocation, and invoking the sink under this lock is the rule-4 deadlock (and the mutex is not reentrant besides). This is the load-bearing constraint for future render work: work that calls out happens before the lock or after release.
//
// One nesting of global locks exists here: formatting a RidError that turns out to be a tag mismatch resolves the owning allocator's name through the RID tag registry, and that happens while this DEMESNES guard is still held. It is safe because the tag registry is a leaf -- nothing is called while its lock is held, so it can never wait on this one. Keep it that way.
//
// The lock() expect fires if a panic escaped this containment. A second route to the same degraded state exists: tag exhaustion inside the LazyLock initializer poisons the LazyLock itself, and every later deref then panics before reaching this expect at all. It then unwinds into guard's outer catch_unwind, so every subsequent demesne call returns Panic with this message (plus per-call stderr backtraces) -- degraded but loud, and it can't deadlock or alias state.
fn with_demesne<R>(
    rid: Rid<handle::Demesne>,
    body: impl FnOnce(&mut Demesne) -> Result<R, FfiError>,
) -> Result<R, FfiError> {
    let mut demesnes = DEMESNES
        .lock()
        .expect("DEMESNES mutex poisoned: a panic escaped the demesne-scoped containment");
    let demesne = match demesnes.get_mut(rid) {
        Some(demesne) => demesne,
        None => {
            let raw = rid.raw();
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!("invalid demesne handle {raw:#x}: stale, destroyed, or never created"),
            ));
        }
    };
    if demesne.poisoned {
        return Err(FfiError::new(
            FfiCode::Poisoned,
            "demesne is poisoned by an earlier panic; its state is suspect -- destroy it",
        ));
    }
    match catch_unwind(AssertUnwindSafe(|| body(demesne))) {
        Ok(result) => result,
        Err(payload) => {
            demesnes
                .get_mut(rid)
                .expect("demesne vanished under the held DEMESNES lock")
                .poisoned = true;
            Err(FfiError::new(FfiCode::Panic, panic_message(&payload)))
        }
    }
}

/// Creates a demesne and returns its handle.
#[buckminster_export(ret_names(demesne))]
fn demesne_create() -> Result<Rid<handle::Demesne>, FfiError> {
    let demesne = Demesne { poisoned: false };
    let rid = DEMESNES
        .lock()
        .expect("DEMESNES mutex poisoned: a panic escaped the demesne-scoped containment")
        .insert(demesne);
    Ok(rid)
}

/// Destroys a demesne. Deliberately works on poisoned demesnes too -- explicit destroy is the teardown-ordering guarantee.
#[buckminster_export]
fn demesne_destroy(demesne: Rid<handle::Demesne>) -> Result<(), FfiError> {
    // Deliberately not with_demesne: destroy must work on poisoned demesnes, and remove gives the detailed RidError for the message.
    let mut demesnes = DEMESNES
        .lock()
        .expect("DEMESNES mutex poisoned: a panic escaped the demesne-scoped containment");
    match demesnes.remove(demesne) {
        Ok(_demesne) => Ok(()),
        Err(why) => Err(invalid_handle_error(demesne, why)),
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
