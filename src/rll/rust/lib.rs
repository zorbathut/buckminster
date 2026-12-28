//! buckminster-rll: the Rendering Low-Level, the engine layer over the raw webgpu.h surface (buckminster-webgpu-sys). Its public API parallels WebGPU, with `GPU` renamed `Render` and objects in place of handles. It targets the webgpu.h contract both providers implement (wgpu-native on desktop, emdawnwebgpu on web); any use of the vendor module (webgpu_sys::wgpu_native) is greppable lock-in and carries a `// vendor:` justification at its use site.

// Core must be a hard reference so its exports survive into any executor linking this crate (same guarantee host-desktop's lib.rs documents).
use buckminster_core as _;

mod binding;
mod command;
pub mod handle;
mod render;
mod resource;
// Public: the platform host calls render_surface_create Rust-to-Rust, since platform pointers have no FFI vocabulary.
pub mod surface;
#[cfg(not(target_os = "emscripten"))]
mod validation;
pub mod vocab;
#[cfg(not(target_os = "emscripten"))]
mod wgpulog;
pub mod windowsurfaces;
mod workaround;
