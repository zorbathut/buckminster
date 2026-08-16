//! Raw bindings to the standard `webgpu.h` C API and to wgpu-native's vendor-extension header. Everything here is `unsafe` and contract-free by construction -- the RLL above this crate is the safe layer; nothing else should call these directly.
//!
//! The modules are split by provider guarantee, not by convenience: `webgpu` is the shared surface every provider implements (wgpu-native on desktop, emdawnwebgpu on web), and RLL code lives against it; `wgpu_native` is the desktop vendor's extensions, so any `wgpu_native::` path in RLL code is greppable vendor lock-in and needs a `// vendor:` justification at the use site (PLAN.md, "webgpu.h divergence" risk).
//!
//! Both modules are bindgen output, committed and guarded by a checksum stamp -- see tools/lib/webgpubindings.py for the staleness rules and `./tool.bat webgpu-bindgen` to regenerate.

pub mod webgpu;

// The vendor module must not exist where the provider is emdawnwebgpu: an accidentally-web-compiled extension call should fail at name resolution, not at link.
#[cfg(not(target_os = "emscripten"))]
pub mod wgpu_native;

#[cfg(test)]
mod tests {
    use super::webgpu::*;

    // Needs no GPU or adapter, so it runs on GPU-less CI -- what it proves is symbol resolution, shared-library loading, and that the provider initializes at all.
    #[test]
    fn instance_create_and_release() {
        unsafe {
            let instance = wgpuCreateInstance(core::ptr::null());
            assert!(!instance.is_null());
            wgpuInstanceRelease(instance);
        }
    }

    // wgpuGetVersion lives in the vendor header: a nonzero return proves the wgpu_native module's symbols link too, pinning the two-module split end to end.
    #[test]
    fn wgpu_native_module_links() {
        let version = unsafe { super::wgpu_native::wgpuGetVersion() };
        assert_ne!(version, 0);
    }
}
