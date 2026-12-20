//! buckminster-ffi-macros: the FFI binding generator's Rust half. #[buckminster_export] turns an idiomatic Rust fn into the `extern "C" buckminster_*` export (guard rails, pointer marshaling, out-params) and registers dump metadata; #[buckminster_struct]/#[buckminster_enum] mark mirrored types. The C# half is generated from the metadata dump by tools/lib/ffigen.py.
//!
//! The type vocabulary is deliberately narrow (see ARCHITECTURE.md, FFI section); anything outside it is a loud compile error here, never a new marshalling layer.

use proc_macro::TokenStream;

mod descriptor;
mod export;
mod mirror;
mod object;
mod shared;
mod trait_gen;
mod wrap;

/// On `fn name(...) -> Result<T, FfiError>` or `fn name(...) -> T`: generates the `#[no_mangle] extern "C" fn buckminster_name(...)` wrapper (guard, pointer checks, marshaling, returns as out-params) plus dump metadata. The Result form is for FFI/lifecycle problems only (stale handles, wrong thread, protocol violations); domain failures are ordinary returned data, and fns without such concerns use the plain form. Args: `audience = "game"` (the API audience of its C# wrapper, by name; without one the wrapper is internal), `ret_names(a, b, ...)` (out-param names; required for tuple returns).
#[proc_macro_attribute]
pub fn buckminster_export(attr: TokenStream, item: TokenStream) -> TokenStream {
    export::expand(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}

/// On a `#[repr(C)]` struct: marks it mirrored (BuckminsterMirrored + dump metadata). Fields may be scalars, mirrored enums, `Flags<E>` sets, or other mirrored structs. Args: `audience = "game"` (the API audience of its C# mirror, by name; without one it's binding-facing, in the crate's .Ffi namespace), `event` (also an event payload: implements EventPayload with a derived type id), `tail` (with `event`: its records carry a variable-length byte tail after the struct, pushed with `EventQueue::push_tail`).
#[proc_macro_attribute]
pub fn buckminster_struct(attr: TokenStream, item: TokenStream) -> TokenStream {
    mirror::expand_struct(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}

/// On a `#[repr(i32)]`/`#[repr(u32)]` unit enum with explicit discriminants: marks it mirrored (BuckminsterMirrored + dump metadata). Args: `audience = "game"` (the API audience of its C# mirror, by name; without one it's binding-facing, in the crate's .Ffi namespace); `flags` (a `#[repr(u32)]` bit vocabulary, one power-of-two bit per discriminant, whose values cross only as `Flags<E>` sets and mirror as a C# `[Flags]` enum).
#[proc_macro_attribute]
pub fn buckminster_enum(attr: TokenStream, item: TokenStream) -> TokenStream {
    mirror::expand_enum(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}

/// On an inherent impl of a demesne-child entry type: per method, generates a demesne-scoped wrapper fn and (except for `create(rust_only)`) runs it through the #[buckminster_export] expansion, plus one MetaObject record joining methods to exports. Method kinds: `&mut self` = method, `#[object(create)]`/`#[object(create(rust_only))]` = constructor returning Option<Self> (None = fail-soft null handle), `#[object(consume)]` = self-by-value op, `#[object(destroy)]` = `fn destroy(self)` (the entry's Drop releases). Args: `prefix = <export name prefix>`, `marker = <handle marker path>`, `access = <accessor fn path>`, and the `cs_class` flag (emit a public C# class named Pascal(prefix); without it the object stays Native.*-only).
#[proc_macro_attribute]
pub fn buckminster_object(attr: TokenStream, item: TokenStream) -> TokenStream {
    object::expand(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}

/// On a `struct Name<'a>` with named fields: a descriptor, an in-only tree that crosses the FFI as one byte arena. Fields are scalars, `Rid`s, `&'a str`, `DescList<'a, T>`, `Option<T>`, enums, flag sets, Copy mirrored structs and nested descriptors; `#[buckminster(default = ...)]` on a scalar or enum field authors the bindings' default. Generates the `{Name}Wire` node, the validating decode, its layout seam and dump metadata. An export parameter written `name: Name<'_>` crosses as the arena. Args: `audience = "game"` (the API audience of its C# class, by name; without one it's binding-facing).
#[proc_macro_attribute]
pub fn buckminster_descriptor(attr: TokenStream, item: TokenStream) -> TokenStream {
    descriptor::expand(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}

/// On an FFI-expressible trait (vocabulary-typed methods returning Result<T, FfiError>): generates the #[repr(C)] vtable, borrowed and owning (Proxy, release-on-Drop) Rust implementations, and dump metadata for the C# interface and thunks. Args: `internal` (C# interface visibility; default public).
#[proc_macro_attribute]
pub fn buckminster_trait(attr: TokenStream, item: TokenStream) -> TokenStream {
    trait_gen::expand(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}
