//! Pieces every generated wrapper shares, whether an object member (object.rs) or an access-owning placed export (export.rs): consumed parameters, which the wrapper removes from their registries before the body runs, and the call-scope hook that wraps the body.

use proc_macro2::TokenStream;
use quote::{format_ident, quote};
use syn::{Attribute, Ident, Type};

use crate::shared;

/// A `#[buckminster(consumes)]` parameter written as the entry type its body receives: `E` crosses as `Rid<E::Marker>`, `Vec<E>` as `&[Rid<E::Marker>]`.
pub struct Consumed {
    pub ident: Ident,
    entry: Type,
    list: bool,
    alias: Ident,
}

/// Whether the parameter is consumed, from its `#[buckminster(...)]` annotations (read from a copy: they still travel to the export, which records them).
pub fn consumed(
    ident: &Ident,
    ty: &Type,
    attrs: &[Attribute],
    free_name: &str,
) -> syn::Result<Option<Consumed>> {
    let parsed = shared::take_param_attrs(&mut attrs.to_vec())?;
    if !parsed.consumes {
        return Ok(None);
    }
    if shared::rid_marker(ty).is_some() || matches!(ty, Type::Reference(_)) {
        return Err(syn::Error::new_spanned(
            ty,
            "a consumed parameter is written as the entry type the body receives (`Entry`, or `Vec<Entry>` for a list); the wrapper removes it, so the body never sees the handle",
        ));
    }
    let (entry, list) = match vec_elem(ty) {
        Some(elem) => (elem, true),
        None => (ty.clone(), false),
    };
    Ok(Some(Consumed {
        ident: ident.clone(),
        entry,
        list,
        alias: format_ident!("__buckminster_consumed_{}_{}", free_name, ident),
    }))
}

fn vec_elem(ty: &Type) -> Option<Type> {
    let Type::Path(path) = ty else {
        return None;
    };
    let segment = path.path.segments.last()?;
    if segment.ident != "Vec" {
        return None;
    }
    let syn::PathArguments::AngleBracketed(args) = &segment.arguments else {
        return None;
    };
    match args.args.first()? {
        syn::GenericArgument::Type(elem) if args.args.len() == 1 => Some(elem.clone()),
        _ => None,
    }
}

impl Consumed {
    /// The marker alias the export's parameter names: a plain path, so the export expansion reads it like any hand-written marker.
    pub fn alias_item(&self) -> TokenStream {
        let alias = &self.alias;
        let entry = &self.entry;
        quote! {
            #[doc(hidden)]
            #[allow(non_camel_case_types)]
            type #alias = <#entry as ::buckminster_core::ffi::ObjectEntry>::Marker;
        }
    }

    /// The export-side declaration: the handle (or handle slice) in place of the entry.
    pub fn export_decl(&self, attrs: &[Attribute]) -> TokenStream {
        let ident = &self.ident;
        let alias = &self.alias;
        if self.list {
            quote!(#(#attrs)* #ident: &[::buckminster_core::rid::Rid<#alias>])
        } else {
            quote!(#(#attrs)* #ident: ::buckminster_core::rid::Rid<#alias>)
        }
    }

    /// Refuses the receiver among the consumed handles, before anything is removed (the removal would leave the receiver stale under its own call).
    pub fn receiver_check(&self, receiver: &Ident, free_name: &str) -> TokenStream {
        let ident = &self.ident;
        let message = format!(
            "{free_name}: `{ident}` passes the receiver itself, which this call cannot consume"
        );
        let found = if self.list {
            quote!(#ident.iter().any(|__rid| __rid.raw() == #receiver.raw()))
        } else {
            quote!(#ident.raw() == #receiver.raw())
        };
        quote! {
            if #found {
                return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, #message));
            }
        }
    }

    /// Removes every consumed handle or none, shadowing the parameter with the removed entries.
    pub fn removal(&self, free_name: &str) -> TokenStream {
        let ident = &self.ident;
        let entry = &self.entry;
        let no_state = format!(
            "{free_name}: demesne {{:#x}} has no state for `{ident}`'s module (it was never initialized there)"
        );
        let remove = if self.list {
            let invalid = format!("{free_name}: {ident}[{{}}]: invalid handle {{:#x}}: {{}}");
            quote! {
                __consumed_registry.remove_all(#ident).map_err(|(__position, __why)| ::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!(#invalid, __position, #ident[__position].raw(), __why)))?
            }
        } else {
            let invalid = format!("{free_name}: {ident}: invalid handle {{:#x}}: {{}}");
            quote! {
                __consumed_registry.remove(#ident).map_err(|__why| ::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!(#invalid, #ident.raw(), __why)))?
            }
        };
        quote! {
            let #ident = {
                let ::core::option::Option::Some(__consumed_registry) = <#entry as ::buckminster_core::ffi::ObjectEntry>::registry(demesne, __d) else {
                    return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!(#no_state, demesne.raw())));
                };
                #remove
            };
        }
    }
}

/// Finds the consumed parameters among a wrapper's extra parameters, fencing the shapes the all-or-none contract can't hold: more than one, or a body that can fail after the removal (only the scope may).
pub fn consumed_params<'a>(
    params: impl Iterator<Item = (&'a Ident, &'a Type, &'a [Attribute])>,
    free_name: &str,
    fallible: bool,
    output: &syn::ReturnType,
) -> syn::Result<Option<Consumed>> {
    let mut found: Option<Consumed> = None;
    for (ident, ty, attrs) in params {
        let Some(consumed) = consumed(ident, ty, attrs, free_name)? else {
            continue;
        };
        if found.is_some() {
            return Err(syn::Error::new_spanned(
                ty,
                "at most one consumed parameter per call: all-or-none across several lists has no consumer yet",
            ));
        }
        found = Some(consumed);
    }
    if found.is_some() && fallible {
        return Err(syn::Error::new_spanned(
            output,
            "a call with a consumed parameter cannot fail: its entries are removed before the body runs, so validate what it needs elsewhere (a provider rejection reports through the scope hook)",
        ));
    }
    Ok(found)
}

/// Runs `body` (which sees `__d` and returns `Result<payload, FfiError>`) through the scope hook, or directly without one.
pub fn scoped(
    scope: Option<&syn::Path>,
    free_name: &str,
    payload: &TokenStream,
    body: TokenStream,
) -> TokenStream {
    let run = quote! {
        move |__d: &mut ::buckminster_core::demesne::Demesne| -> ::core::result::Result<#payload, ::buckminster_core::ffi::FfiError> {
            #body
        }
    };
    match scope {
        Some(scope) => quote! {
            <#scope as ::buckminster_core::ffi::CallScope>::run(demesne, __d, #free_name, #run)
        },
        None => quote! {
            (#run)(__d)
        },
    }
}
