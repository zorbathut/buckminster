//! RID handle markers for this crate. See buckminster_core::handle for why markers are distinct from allocator payloads.
//!
//! A platform host's window allocator mints `Rid<Window>`, and the windowing vocabulary names the same marker, so the generated `RidWindow` lives in this module's assembly, where ModuleWindow can name it.

buckminster_core::buckminster_handle_markers!(Window);
