//! RID handle markers for this crate. See buckminster_core::handle for why markers are distinct from allocator payloads.
//!
//! Markers live in their own module rather than beside the code that allocates them so they can be named after the concept: platform.rs already imports winit's `Window`, and a second `Window` there would be a redefinition.

buckminster_core::buckminster_handle_markers!(Window);
