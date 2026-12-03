//! RID handle markers for this crate: zero-sized types naming what a `Rid<M>` refers to.
//!
//! A marker is separate from what the allocator stores: storage may change freely, but the marker must not, because it is the name the generated C# handle type carries.

crate::buckminster_handle_markers!(Demesne, TestObject, TestPart);
