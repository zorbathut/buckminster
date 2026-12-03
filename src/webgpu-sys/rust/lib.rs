//! Raw bindings to the standard `webgpu.h` C API and to wgpu-native's vendor-extension header. Everything here is `unsafe`; the RLL is the safe layer, and nothing else should call these directly.
//!
//! Split by provider guarantee: `webgpu` is the surface every provider implements (wgpu-native on desktop, emdawnwebgpu on web); `wgpu_native` is the desktop vendor's extensions, so any `wgpu_native::` path in RLL code is greppable lock-in and needs a `// vendor:` justification at the use site (PLAN.md, "webgpu.h divergence" risk).
//!
//! Both are committed bindgen output guarded by a checksum stamp: see tools/lib/webgpubindings.py, and `./tool.bat webgpu-bindgen` to regenerate.

pub mod webgpu;

// The vendor module must not exist where the provider is emdawnwebgpu: an accidentally-web-compiled extension call should fail at name resolution, not at link.
#[cfg(not(target_os = "emscripten"))]
pub mod wgpu_native;

// Likewise the web provider's own surface source, which only exists there.
#[cfg(target_os = "emscripten")]
#[allow(non_upper_case_globals, non_snake_case)]
pub mod emscripten;

#[cfg(test)]
mod tests {
    use super::webgpu::*;

    // Needs no adapter, so it runs on GPU-less CI: proves symbol resolution, library loading, and provider init.
    #[buckminster_test_support::test]
    fn instance_create_and_release() {
        unsafe {
            let instance = wgpuCreateInstance(core::ptr::null());
            assert!(!instance.is_null());
            wgpuInstanceRelease(instance);
        }
    }

    // wgpuGetVersion lives in the vendor header, so this proves the wgpu_native module links too.
    #[buckminster_test_support::test]
    fn wgpu_native_module_links() {
        let version = unsafe { super::wgpu_native::wgpuGetVersion() };
        assert_ne!(version, 0);
    }
}
