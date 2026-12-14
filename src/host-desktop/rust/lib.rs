//! buckminster-host-desktop: the desktop executor's Rust half, the native link root C# loads on desktop (core is a library linked into this cdylib), and the home of the winit platform layer (platform.rs).

// Hard references: an unreferenced dependency is not linked into the cdylib at all, silently dropping every buckminster_* export it defines. The macro paths below also reference core; these lines are the guarantee that survives refactors. An optional package's line is gated on its feature, so an export whose project doesn't use the package leaves it out (Cargo.toml).
use buckminster_core as _;
#[cfg(feature = "format-png-read")]
use buckminster_format_png_read as _;
#[cfg(feature = "gamepad")]
use buckminster_gamepad as _;
use buckminster_general as _;
use buckminster_input as _;
use buckminster_rll as _;
#[cfg(feature = "text")]
use buckminster_text as _;
use buckminster_windowing as _;

mod platform;
#[cfg(target_os = "macos")]
mod quit;
mod semantics;

use buckminster_core::ffi::buckminster_export;

/// Permanent multi-crate canary: proves a non-core crate's #[buckminster_export] survives the macro -> dump -> ffigen -> pinvoke pipeline. The desktop host calls it once at startup and fails on a wrong answer.
#[buckminster_export]
fn test_host_probe(x: i32) -> i32 {
    x.wrapping_mul(2).wrapping_add(1)
}

/// Permanent cross-crate handle canary: the marker belongs to core while the export lives here, proving handle identity follows the marker's crate, not the exporting one. That decides which assembly the generated C# handle lands in.
#[buckminster_export(ret_names(raw))]
fn test_host_handle_probe(
    demesne: buckminster_core::rid::Rid<buckminster_core::handle::Demesne>,
) -> u64 {
    demesne.raw()
}

#[cfg(test)]
mod window_live;

#[cfg(test)]
mod tests {
    use buckminster_core::ffi::FfiCode;

    fn probe(x: i32) -> i32 {
        let mut out = 0i32;
        let code = unsafe { super::buckminster_test_host_probe(x, &mut out) };
        assert_eq!(code, FfiCode::Ok as i32);
        out
    }

    #[buckminster_test_support::test]
    fn probe_round_trips_through_the_generated_extern() {
        assert_eq!(probe(20), 41);
        assert_eq!(probe(-1), -1);
        assert_eq!(probe(i32::MAX), i32::MAX.wrapping_mul(2).wrapping_add(1));
    }
}
