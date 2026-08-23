//! buckminster-rll: the Rendering Low-Level -- the engine layer over the raw webgpu.h surface (buckminster-webgpu-sys), exposed to C# through the standard binding generator. RLL code targets the shared webgpu.h contract that both providers implement (wgpu-native on desktop, emdawnwebgpu on web at M7); any use of the vendor module (webgpu_sys::wgpu_native) is greppable lock-in and carries a `// vendor:` justification at its use site.

// Core must be a hard reference so its exports survive into any executor linking this crate (same guarantee host-desktop's lib.rs documents).
use buckminster_core as _;

pub mod handle;
mod render;
mod resource;
// Public (not just exported): the platform host calls render_surface_create Rust-to-Rust, since platform pointers have no FFI vocabulary.
pub mod surface;
