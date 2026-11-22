//! RID handle markers for this crate. See buckminster_core::handle for why markers are distinct from allocator payloads.
//!
//! A separate module so the marker can be named `Window` without colliding with winit's `Window` in platform.rs.

buckminster_core::buckminster_handle_markers!(Window);
