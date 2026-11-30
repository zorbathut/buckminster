//! `#[buckminster_test_support::test]`: a test whose body runs under the strict log guard. Re-exported by buckminster-test-support, the crate tests name it through.

use proc_macro::TokenStream;
use quote::quote;
use syn::parse::Nothing;
use syn::{AttrStyle, ItemFn, ReturnType, parse_macro_input};

/// Marks a test and opens its body with `let log = buckminster_test_support::log_strict();`, so any Warn or Error record the test emits fails it unless the body declared it with `log.expect(..)`. Other attributes (`#[should_panic]`, `#[ignore]`, `#[cfg]`) pass through.
#[proc_macro_attribute]
pub fn test(args: TokenStream, item: TokenStream) -> TokenStream {
    parse_macro_input!(args as Nothing);
    let ItemFn {
        attrs,
        vis,
        sig,
        block,
    } = parse_macro_input!(item as ItemFn);
    let (inner, outer): (Vec<_>, Vec<_>) = attrs
        .into_iter()
        .partition(|attribute| matches!(attribute.style, AttrStyle::Inner(_)));
    let output = match &sig.output {
        ReturnType::Default => quote! { () },
        ReturnType::Type(_, ty) => quote! { #ty },
    };
    let statements = &block.stmts;
    // The body runs under catch_unwind so the guard checks after it, never during an unwind: a panicking test (a #[should_panic] one included) still fails on an undeclared record, and the guard's own panic replaces the body's payload. `log` is spelled at call-site hygiene so the body can name it, and drops after the body's own locals, whose drops may log too.
    quote! {
        #(#outer)*
        #[::core::prelude::v1::test]
        #vis #sig {
            #(#inner)*
            #[allow(unused_variables)]
            let log = ::buckminster_test_support::log_strict();
            let outcome = ::std::panic::catch_unwind(::std::panic::AssertUnwindSafe(|| -> #output { #(#statements)* }));
            ::std::mem::drop(log);
            match outcome {
                ::std::result::Result::Ok(value) => value,
                ::std::result::Result::Err(payload) => ::std::panic::resume_unwind(payload),
            }
        }
    }
    .into()
}
