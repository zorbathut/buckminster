//! RID handle markers for this crate. See buckminster_core::handle for why markers are distinct from allocator payloads; the generated C# handle types (RidTexture, RidEncoder, RidSurface) land in this crate's assembly because identity follows the marker's owner.

buckminster_core::buckminster_handle_markers!(Texture, Encoder, Surface);
