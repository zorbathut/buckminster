//! buckminster-ffi-macros: the FFI binding generator's Rust half. #[buckminster_export] turns an idiomatic Rust fn into the `extern "C" buckminster_*` export (guard rails, pointer marshaling, out-params) and registers dump metadata; #[buckminster_struct]/#[buckminster_enum] mark mirrored types. The C# half is generated from the metadata dump by tools/lib/ffigen.py.
//!
//! The type vocabulary is deliberately narrow (see ARCHITECTURE.md, FFI section); anything outside it is a loud compile error here, never a new marshalling layer.

use proc_macro::TokenStream;

mod export;
mod mirror;
mod shared;
mod trait_gen;

/// On an idiomatic `fn name(...) -> Result<T, FfiError>` or plain `fn name(...) -> T`: generates the `#[no_mangle] extern "C" fn buckminster_name(...)` wrapper (guard, pointer checks, span/str marshaling, returns -> out-params) plus dump metadata. The Result form is for FFI/lifecycle problems only (stale handles, wrong thread, protocol violations); domain failures are ordinary returned data, and a fn with no FFI-lifecycle concerns declares the plain form. Args: `public` (generated C# wrapper visibility), `ret_names(a, b, ...)` (out-param / tuple-field names; required for tuple returns).
#[proc_macro_attribute]
pub fn buckminster_export(attr: TokenStream, item: TokenStream) -> TokenStream {
    export::expand(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}

/// On a `#[repr(C)]` struct: marks it mirrored (BuckminsterMirrored + dump metadata). Fields must be scalars or other mirrored structs. Args: `public` (generated C# mirror visibility).
#[proc_macro_attribute]
pub fn buckminster_struct(attr: TokenStream, item: TokenStream) -> TokenStream {
    mirror::expand_struct(attr.into(), item.into())
        .unwrap_or_else(syn::Error::into_compile_error)
        .into()
}

/// On a `#[repr(i32)]`/`#[repr(u32)]` unit enum with explicit discriminants: marks it mirrored (BuckminsterMirrored + dump metadata). Args: `public` (generated C# mirror visibility).
#[proc_macro_attribute]
pub fn buckminster_enum(attr: TokenStream, item: TokenStream) -> TokenStream {
    mirror::expand_enum(attr.into(), item.into())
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
