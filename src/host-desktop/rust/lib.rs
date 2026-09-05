//! buckminster-host-desktop: the desktop executor's Rust half -- the native link root C# loads on desktop (host-as-executor composition: core is a library linked into this cdylib, not the other way around), and the home of the winit platform layer (platform.rs).

// Core and the RLL must be hard references of this crate: an unreferenced dependency is not linked into the cdylib at all, which would silently drop every buckminster_* export it defines. The macro-emitted ::buckminster_core:: paths below reference core too; these lines are the explicit guarantee that survives refactors (underscore imports: linkage only, no re-exported API).
use buckminster_core as _;
use buckminster_input as _;
use buckminster_rll as _;
use buckminster_windowing as _;

pub mod handle;
pub mod platform;

use buckminster_core::ffi::buckminster_export;

/// Permanent multi-crate canary: proves a non-core crate's #[buckminster_export] survives the whole macro -> dump -> ffigen -> pinvoke pipeline. The desktop host calls it once at startup and fails loudly on a wrong answer.
#[buckminster_export]
fn test_host_probe(x: i32) -> i32 {
    x.wrapping_mul(2).wrapping_add(1)
}

/// Permanent cross-crate handle canary: the marker belongs to core while the export lives here, which is the case that proves handle identity follows the MARKER's crate rather than the exporting one -- the distinction that decides which assembly the generated C# handle lands in, and which no same-crate export can exercise.
#[buckminster_export(ret_names(raw))]
fn test_host_handle_probe(
    demesne: buckminster_core::rid::Rid<buckminster_core::handle::Demesne>,
) -> u64 {
    demesne.raw()
}

#[cfg(test)]
mod tests {
    use buckminster_core::ffi::FfiCode;

    fn probe(x: i32) -> i32 {
        let mut out = 0i32;
        let code = unsafe { super::buckminster_test_host_probe(x, &mut out) };
        assert_eq!(code, FfiCode::Ok as i32);
        out
    }

    #[test]
    fn probe_round_trips_through_the_generated_extern() {
        assert_eq!(probe(20), 41);
        assert_eq!(probe(-1), -1);
        assert_eq!(probe(i32::MAX), i32::MAX.wrapping_mul(2).wrapping_add(1));
    }
}
