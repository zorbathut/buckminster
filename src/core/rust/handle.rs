//! RID handle markers for this crate: zero-sized types naming what a `Rid<M>` refers to.
//!
//! A marker is deliberately separate from whatever the allocator stores. Storage is free to change -- boxing, interior mutability, a different representation entirely -- while the handle's identity is exactly what must not, because it is the name the generated C# handle type carries.

/// Declares RID handle markers.
#[macro_export]
macro_rules! buckminster_handle_markers {
    ($($(#[$attr:meta])* $name:ident),* $(,)?) => {
        $(
            $(#[$attr])*
            pub struct $name;
        )*
    };
}

buckminster_handle_markers!(Demesne);
