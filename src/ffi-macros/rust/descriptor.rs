//! #[buckminster_descriptor] expansion: an in-only tree of fields that crosses the FFI as one byte arena (core's ffi/desc.rs has the wire rules). The struct stays as written; alongside it land its `{Name}Wire` node (repr(C), every field the field type's `DescField::Wire`), the validating `DescField` decode, the wire node's layout seam, and dump metadata. Field kinds dispatch through `DescField`, so syntax matters only for metadata: scalars, `Rid<M>`, `&'a str`, `DescList<'a, T>`, `Option<T>`, and named types (enums, flag sets, Copy mirrored structs, nested descriptors), which the emitter resolves by name.

use proc_macro2::TokenStream;
use quote::{format_ident, quote};
use syn::visit_mut::VisitMut;
use syn::{Fields, GenericParam, ItemStruct, Lifetime, Type};

use crate::shared::{self, Scalar};

/// Rewrites every lifetime in a type to 'static: the wire form of a field never borrows, so `<T<'static> as DescField<'static>>::Wire` names it without the struct's lifetime.
struct StaticLifetimes;

impl VisitMut for StaticLifetimes {
    fn visit_lifetime_mut(&mut self, lifetime: &mut Lifetime) {
        *lifetime = Lifetime::new("'static", lifetime.span());
    }
}

pub fn static_type(ty: &Type) -> Type {
    to_static(ty)
}

fn to_static(ty: &Type) -> Type {
    let mut ty = ty.clone();
    StaticLifetimes.visit_type_mut(&mut ty);
    ty
}

/// The last path segment's name and its type arguments, for recognizing Rid, DescList, Option and PhantomData by token.
fn last_segment(ty: &Type) -> Option<(String, Vec<Type>)> {
    let Type::Path(path) = ty else {
        return None;
    };
    let segment = path.path.segments.last()?;
    let args = match &segment.arguments {
        syn::PathArguments::AngleBracketed(args) => args
            .args
            .iter()
            .filter_map(|arg| match arg {
                syn::GenericArgument::Type(ty) => Some(ty.clone()),
                _ => None,
            })
            .collect(),
        _ => Vec::new(),
    };
    Some((segment.ident.to_string(), args))
}

/// The dump's MetaType for a descriptor field type, by syntax.
fn meta_type(ty: &Type) -> syn::Result<TokenStream> {
    if let Some(scalar) = Scalar::from_type(ty) {
        let scalar = scalar.meta_tokens();
        return Ok(quote!(::buckminster_core::ffi::meta::MetaType::Scalar { scalar: #scalar }));
    }
    if let Some(marker) = shared::rid_marker(ty) {
        return Ok(
            quote!(::buckminster_core::ffi::meta::MetaType::Rid { crate_name: <#marker as ::buckminster_core::ffi::meta::BuckminsterHandle>::CRATE, name: <#marker as ::buckminster_core::ffi::meta::BuckminsterHandle>::NAME }),
        );
    }
    if let Type::Reference(reference) = ty
        && let Type::Path(path) = &*reference.elem
        && path.path.is_ident("str")
    {
        return Ok(quote!(::buckminster_core::ffi::meta::MetaType::Str));
    }
    match last_segment(ty) {
        Some((name, args)) if name == "DescList" && args.len() == 1 => {
            let elem = meta_type(&args[0])?;
            Ok(quote!(::buckminster_core::ffi::meta::MetaType::List { elem: &#elem }))
        }
        Some((name, args)) if name == "Option" && args.len() == 1 => {
            let inner = meta_type(&args[0])?;
            Ok(quote!(::buckminster_core::ffi::meta::MetaType::Option { inner: &#inner }))
        }
        Some(_) => {
            let named = to_static(ty);
            Ok(
                quote!(::buckminster_core::ffi::meta::MetaType::Mirror { crate_name: <#named as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#named as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME }),
            )
        }
        None => Err(syn::Error::new_spanned(
            ty,
            "unsupported descriptor field type: expected a scalar, Rid, &'a str, DescList, Option, or a named enum, flag set, mirrored struct or descriptor",
        )),
    }
}

pub fn expand(attr: TokenStream, item: TokenStream) -> syn::Result<TokenStream> {
    let args = shared::parse_args(attr, &["audience"])?;
    let mut item: ItemStruct = syn::parse2(item)?;
    let lifetimes: Vec<&syn::LifetimeParam> = item
        .generics
        .params
        .iter()
        .filter_map(|param| match param {
            GenericParam::Lifetime(lifetime) => Some(lifetime),
            _ => None,
        })
        .collect();
    if lifetimes.len() != 1 || item.generics.params.len() != 1 {
        return Err(syn::Error::new_spanned(
            &item.generics,
            "a #[buckminster_descriptor] has exactly one lifetime parameter and nothing else (`struct Name<'a>`); a descriptor with no borrowed fields anchors it with a PhantomData<&'a ()> field, which stays off the wire. The lifetime is how an export parameter is recognized as a descriptor.",
        ));
    }
    let lifetime = lifetimes[0].lifetime.clone();
    let Fields::Named(fields) = &mut item.fields else {
        return Err(syn::Error::new_spanned(
            &item.ident,
            "#[buckminster_descriptor] requires named fields",
        ));
    };

    let name = item.ident.clone();
    let name_str = name.to_string();
    let wire = format_ident!("{}Wire", name);
    let mut wire_fields: Vec<TokenStream> = Vec::new();
    let mut wire_field_names = Vec::new();
    let mut decodes: Vec<TokenStream> = Vec::new();
    let mut checks: Vec<TokenStream> = Vec::new();
    let mut meta_fields: Vec<TokenStream> = Vec::new();
    for field in &mut fields.named {
        let field_ident = field.ident.clone().expect("named fields have idents");
        let field_name = shared::ident_name(&field_ident);
        let attrs = shared::take_param_attrs(&mut field.attrs)?;
        if attrs.consumes {
            return Err(syn::Error::new_spanned(
                &field.ty,
                "`consumes` describes a call, not a descriptor field",
            ));
        }
        if attrs.bytes_of {
            return Err(syn::Error::new_spanned(
                &field.ty,
                "`bytes_of` describes a call's parameter, not a descriptor field",
            ));
        }
        if let Some((segment, _)) = last_segment(&field.ty)
            && segment == "PhantomData"
        {
            if attrs.default.is_some() {
                return Err(syn::Error::new_spanned(
                    &field.ty,
                    "a PhantomData field takes no default",
                ));
            }
            decodes.push(quote!(#field_ident: ::core::marker::PhantomData));
            continue;
        }
        let ty = &field.ty;
        let ty_static = to_static(ty);
        wire_fields.push(quote!(pub #field_ident: <#ty_static as ::buckminster_core::ffi::desc::DescField<'static>>::Wire));
        wire_field_names.push(field_ident.clone());
        decodes.push(quote! {
            #field_ident: <#ty as ::buckminster_core::ffi::desc::DescField<#lifetime>>::decode(wire.#field_ident, arena).map_err(|error| ::buckminster_core::ffi::desc::at_field(#field_name, error))?
        });
        let default = match &attrs.default {
            None => quote!(::core::option::Option::None),
            Some(value) => {
                let named_or_scalar = Scalar::from_type(ty).is_some()
                    || (shared::rid_marker(ty).is_none()
                        && matches!(ty, Type::Path(_))
                        && !matches!(last_segment(ty), Some((segment, _)) if segment == "DescList" || segment == "Option"));
                if !named_or_scalar {
                    return Err(syn::Error::new_spanned(
                        value,
                        "defaults go on scalar and enum fields only (lists default to empty and options to absent)",
                    ));
                }
                let (meta, check) = shared::default_tokens(value, &ty_static)?;
                checks.push(check);
                quote!(::core::option::Option::Some(#meta))
            }
        };
        let meta = meta_type(ty)?;
        let docs = shared::docs_tokens(&shared::doc_lines(&field.attrs));
        meta_fields.push(quote!(::buckminster_core::ffi::meta::MetaDescField { name: #field_name, ty: #meta, docs: #docs, default: #default }));
    }

    if wire_field_names.is_empty() {
        // A zero-size node would make the root and the next node share offset 0, and a list of them would never run past the arena.
        return Err(syn::Error::new_spanned(
            &name,
            "a #[buckminster_descriptor] needs at least one field on the wire",
        ));
    }
    let layout = crate::mirror::layout_export(&wire, &wire_field_names);
    let docs = shared::docs_tokens(&shared::doc_lines(&item.attrs));
    // A descriptor without an audience is binding-facing, as a mirror is.
    let audience = shared::audience_tokens(
        args.audience.as_deref(),
        Some(shared::AUDIENCE_TYPE_DEFAULT),
    );
    let wire_doc = format!(
        " The arena node of `{name_str}`, generated by #[buckminster_descriptor]: every field in its wire form, valid for any bit pattern, read unaligned."
    );
    Ok(quote! {
        #item

        #[doc = #wire_doc]
        #[doc(hidden)]
        #[repr(C)]
        #[derive(Clone, Copy)]
        pub struct #wire {
            #(#wire_fields),*
        }

        unsafe impl<#lifetime> ::buckminster_core::ffi::desc::DescField<#lifetime> for #name<#lifetime> {
            type Wire = #wire;
            fn decode(wire: #wire, arena: &#lifetime [u8]) -> ::core::result::Result<#name<#lifetime>, ::std::string::String> {
                Ok(#name {
                    #(#decodes),*
                })
            }
        }

        impl<#lifetime> ::buckminster_core::ffi::desc::BuckminsterDescriptor<#lifetime> for #name<#lifetime> {}

        #(#checks)*

        #layout

        #[cfg(feature = "ffi-dump")]
        impl ::buckminster_core::ffi::meta::BuckminsterMirror for #name<'static> {
            const CRATE: &'static str = ::core::env!("CARGO_PKG_NAME");
            const NAME: &'static str = #name_str;
        }

        #[cfg(feature = "ffi-dump")]
        ::buckminster_core::ffi::inventory::submit! {
            ::buckminster_core::ffi::meta::MetaDescriptor {
                crate_name: ::core::env!("CARGO_PKG_NAME"),
                name: #name_str,
                docs: #docs,
                audience: #audience,
                fields: &[#(#meta_fields),*],
            }
        }
    })
}

#[cfg(test)]
mod tests {
    use quote::quote;

    // A field named after a Rust keyword is written raw (`r#type`, as WebGPU's binding layouts have); the dump records the plain name, which is what every emitter spells.
    #[buckminster_test_support::test]
    fn raw_identifier_field_is_recorded_without_its_prefix() {
        let expansion = super::expand(
            quote!(),
            quote! {
                #[derive(Clone, Copy)]
                pub struct Probe<'a> {
                    pub r#type: u32,
                    pub lifetime: PhantomData<&'a ()>,
                }
            },
        )
        .expect("a scalar descriptor expands")
        .to_string();
        assert!(
            expansion.contains("\"type\""),
            "the plain name is recorded: {expansion}"
        );
        assert!(
            !expansion.contains("\"r#type\""),
            "the raw prefix never reaches the dump: {expansion}"
        );
    }
}
