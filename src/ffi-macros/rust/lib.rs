//! buckminster-ffi-macros: the FFI binding generator's Rust half. #[buckminster_export] turns an idiomatic Rust fn into the `extern "C" buckminster_*` export (guard rails, pointer marshaling, out-params) and registers dump metadata; #[buckminster_struct]/#[buckminster_enum] mark mirrored types. The C# half is generated from the metadata dump by tools/lib/ffigen.py.
//!
//! The type vocabulary is deliberately narrow (see ARCHITECTURE.md, FFI section); anything outside it is a loud compile error here, never a new marshalling layer.

use proc_macro::TokenStream;

mod export;
mod mirror;
mod object;
mod shared;
mod trait_gen;

/// On an idiomatic `fn name(...) -> Result<T, FfiError>` or plain `fn name(...) -> T`: generates the `#[no_mangle] extern "C" fn buckminster_name(...)` wrapper (guard, pointer checks, span/str marshaling, returns -> out-params) plus dump metadata. The Result form is for FFI/lifecycle problems only (stale handles, wrong thread, protocol violations); domain failures are ordinary returned data, and a fn with no FFI-lifecycle concerns declares the plain form. Args: `public` (generated C# wrapper visibility), `ret_names(a, b, ...)` (out-param / tuple-field names; required for tuple returns).
#[proc_macro_attribute]
pub fn buckminster_export(attr: TokenStream, item: TokenStream) -> TokenStream {
    export::expand(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}

/// On a `#[repr(C)]` struct: marks it mirrored (BuckminsterMirrored + dump metadata). Fields may be scalars, mirrored enums, `Flags<E>` sets, or other mirrored structs (each serializes and validates through its own impl). Args: `public` (generated C# mirror visibility).
#[proc_macro_attribute]
pub fn buckminster_struct(attr: TokenStream, item: TokenStream) -> TokenStream {
    mirror::expand_struct(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}

/// On a `#[repr(i32)]`/`#[repr(u32)]` unit enum with explicit discriminants: marks it mirrored (BuckminsterMirrored + dump metadata). Args: `public` (generated C# mirror visibility); `flags` (the enum is a bit vocabulary -- `#[repr(u32)]`, every discriminant one power-of-two bit -- whose values cross as `Flags<E>` sets, never bare, and whose C# mirror is a `[Flags]` enum).
#[proc_macro_attribute]
pub fn buckminster_enum(attr: TokenStream, item: TokenStream) -> TokenStream {
    mirror::expand_enum(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}

/// On an inherent impl of a demesne-child entry type: per method, generates the demesne-scoped wrapper fn (access check -> child-registry accessor -> handle resolution -> dispatch) and -- except for `create(rust_only)` -- runs it through the #[buckminster_export] expansion, so the extern wrapper and dump metadata match a hand-written export exactly; plus one MetaObject record joining methods to exports for the C# class emitter. Method kinds: `&mut self` = method, `#[object(create)]`/`#[object(create(rust_only))]` = constructor returning Option<Self> (None = fail-soft null handle), `#[object(consume)]` = self-by-value op, `#[object(destroy)]` = `fn destroy(self)` (the entry's Drop releases). Args: `prefix = <export name prefix>`, `marker = <handle marker path>`, `access = <accessor fn path>`, and the `cs_class` flag (emit a public C# class named Pascal(prefix) over the exports; without it the object stays Native.*-only).
#[proc_macro_attribute]
pub fn buckminster_object(attr: TokenStream, item: TokenStream) -> TokenStream {
    object::expand(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}

/// On an FFI-expressible trait (methods take vocabulary types and return Result<T, FfiError>): generates the #[repr(C)] vtable, the borrowed (vtable) and owning (Proxy, release-on-Drop) Rust implementations, and dump metadata for the generated public C# interface + thunks. No args.
#[proc_macro_attribute]
pub fn buckminster_trait(attr: TokenStream, item: TokenStream) -> TokenStream {
    trait_gen::expand(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}
