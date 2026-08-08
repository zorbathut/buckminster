//! RID handle markers for this crate: zero-sized types naming what a `Rid<M>` refers to.
//!
//! A marker is deliberately separate from whatever the allocator stores. Storage is free to change -- boxing, interior mutability, a different representation entirely -- while the handle's identity is exactly what must not, because it is the name the generated C# handle type carries.

/// Declares RID handle markers: the ZST plus, in dump builds, the identity the C# emitter names the generated handle type after.
///
/// The identity comes from `stringify!` rather than a hand-written string on purpose. A marker's whole job is to be an identity, so a `NAME` that could silently disagree with the type it sits on would be the one drift this system cannot tolerate -- and it is the same reason `BuckminsterMirror`'s identity is macro-derived rather than authored.
#[macro_export]
macro_rules! buckminster_handle_markers {
    ($($(#[$attr:meta])* $name:ident),* $(,)?) => {
        $(
            $(#[$attr])*
            pub struct $name;

            #[cfg(feature = "ffi-dump")]
            impl $crate::ffi::meta::BuckminsterHandle for $name {
                const CRATE: &'static str = ::core::env!("CARGO_PKG_NAME");
                const NAME: &'static str = ::core::stringify!($name);
            }
        )*
    };
}

buckminster_handle_markers!(Demesne);
