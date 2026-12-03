//! #[buckminster_object] expansion: Rust owns the object, C# calls in. Each method gains a synthesized demesne-scoped free fn (access check -> child accessor -> handle resolution -> dispatch), fed through the #[buckminster_export] expansion so it matches a hand-written export exactly.
//!
//! The parent is hardcoded to Demesne until a second parent kind exists. An accessor returns None when the module state it reads was never attached to the demesne (Demesne::insert_state), which the error text names generically, since any module crate may own objects.

use proc_macro2::TokenStream;
use quote::{format_ident, quote};
use syn::punctuated::Punctuated;
use syn::{Attribute, FnArg, Ident, ImplItem, ImplItemFn, ItemImpl, Meta, Pat, Token, Type};

use crate::shared;

struct ObjectArgs {
    prefix: Ident,
    marker: syn::Path,
    access: syn::Path,
    cs_class: bool,
    // False for cs_class(internal): a plumbing or probe class kept out of the public API.
    cs_public: bool,
}

fn parse_object_args(attr: TokenStream) -> syn::Result<ObjectArgs> {
    let mut prefix: Option<Ident> = None;
    let mut marker: Option<syn::Path> = None;
    let mut access: Option<syn::Path> = None;
    let mut cs_class = false;
    let mut cs_public = true;
    let metas: Punctuated<Meta, Token![,]> =
        syn::parse::Parser::parse2(Punctuated::parse_terminated, attr)?;
    for meta in metas {
        if let Meta::Path(path) = &meta
            && path.is_ident("cs_class")
        {
            cs_class = true;
            continue;
        }
        if let Meta::List(list) = &meta
            && list.path.is_ident("cs_class")
        {
            let inner: Ident = list.parse_args()?;
            if inner != "internal" {
                return Err(syn::Error::new_spanned(
                    inner,
                    "unsupported cs_class option: expected `internal`",
                ));
            }
            cs_class = true;
            cs_public = false;
            continue;
        }
        let Meta::NameValue(pair) = &meta else {
            return Err(syn::Error::new_spanned(
                meta,
                "unsupported argument: expected `prefix = <ident>`, `marker = <path>`, `access = <path>`, or the `cs_class` / `cs_class(internal)` flag",
            ));
        };
        let syn::Expr::Path(value) = &pair.value else {
            return Err(syn::Error::new_spanned(
                &pair.value,
                "the argument value must be a plain path",
            ));
        };
        if pair.path.is_ident("prefix") {
            prefix = Some(value.path.require_ident()?.clone());
        } else if pair.path.is_ident("marker") {
            marker = Some(value.path.clone());
        } else if pair.path.is_ident("access") {
            access = Some(value.path.clone());
        } else {
            return Err(syn::Error::new_spanned(
                &pair.path,
                "unsupported argument: expected `prefix`, `marker`, `access`, or the `cs_class` flag",
            ));
        }
    }
    let missing = |what: &str| {
        syn::Error::new(
            proc_macro2::Span::call_site(),
            format!("#[buckminster_object] requires `{what} = ...`"),
        )
    };
    Ok(ObjectArgs {
        prefix: prefix.ok_or_else(|| missing("prefix"))?,
        marker: marker.ok_or_else(|| missing("marker"))?,
        access: access.ok_or_else(|| missing("access"))?,
        cs_class,
        cs_public,
    })
}

enum Kind {
    Create { rust_only: bool },
    // `internal`: kept off the binding's object class (Native-only).
    Method { internal: bool },
    Getter,
    Consume,
    Destroy,
}

/// Reads the method's `#[object(...)]` mark (if any) and infers the kind; also reports which attr index to strip.
fn classify_kind(method: &ImplItemFn) -> syn::Result<(Kind, Option<usize>)> {
    let mut found: Option<(Kind, usize)> = None;
    for (index, attr) in method.attrs.iter().enumerate() {
        if !attr.path().is_ident("object") {
            continue;
        }
        if found.is_some() {
            return Err(syn::Error::new_spanned(
                attr,
                "duplicate #[object(...)] mark",
            ));
        }
        let meta: Meta = attr.parse_args()?;
        let kind = match &meta {
            Meta::Path(path) if path.is_ident("create") => Kind::Create { rust_only: false },
            Meta::Path(path) if path.is_ident("consume") => Kind::Consume,
            Meta::Path(path) if path.is_ident("destroy") => Kind::Destroy,
            Meta::Path(path) if path.is_ident("getter") => Kind::Getter,
            Meta::Path(path) if path.is_ident("internal") => Kind::Method { internal: true },
            Meta::List(list) if list.path.is_ident("create") => {
                let inner: Ident = list.parse_args()?;
                if inner != "rust_only" {
                    return Err(syn::Error::new_spanned(
                        inner,
                        "unsupported create option: expected `rust_only`",
                    ));
                }
                Kind::Create { rust_only: true }
            }
            _ => {
                return Err(syn::Error::new_spanned(
                    meta,
                    "unsupported #[object(...)] kind: expected `create`, `create(rust_only)`, `getter`, `internal`, `consume`, or `destroy`",
                ));
            }
        };
        found = Some((kind, index));
    }
    match found {
        Some((kind, index)) => Ok((kind, Some(index))),
        None => {
            // No mark: must take &mut self. A &self method has no consumer, and a missing receiver means a forgotten mark.
            let Some(receiver) = method.sig.receiver() else {
                return Err(syn::Error::new_spanned(
                    &method.sig,
                    "an object method without a #[object(...)] mark must take &mut self; associated fns need #[object(create)] (or create(rust_only))",
                ));
            };
            if receiver.reference.is_none() || receiver.mutability.is_none() {
                return Err(syn::Error::new_spanned(
                    receiver,
                    "object methods take &mut self (self-by-value is #[object(consume)] or #[object(destroy)])",
                ));
            }
            Ok((Kind::Method { internal: false }, None))
        }
    }
}

/// One parameter after the receiver: its ident, declared type, and its `#[buckminster(...)]` annotations, which move from the impl method (Rust rejects unknown parameter attributes) onto the synthesized export, whose expansion reads them.
struct MethodParam {
    ident: Ident,
    ty: Type,
    attrs: Vec<Attribute>,
}

fn typed_params(method: &mut ImplItemFn) -> syn::Result<Vec<MethodParam>> {
    let mut params = Vec::new();
    for input in &mut method.sig.inputs {
        let FnArg::Typed(typed) = input else {
            continue;
        };
        let (annotations, kept): (Vec<Attribute>, Vec<Attribute>) = typed
            .attrs
            .drain(..)
            .partition(|attr| attr.path().is_ident("buckminster"));
        typed.attrs = kept;
        let Pat::Ident(pat) = &*typed.pat else {
            return Err(syn::Error::new_spanned(
                &typed.pat,
                "object method parameters must be plain identifiers",
            ));
        };
        params.push(MethodParam {
            ident: pat.ident.clone(),
            ty: (*typed.ty).clone(),
            attrs: annotations,
        });
    }
    Ok(params)
}

/// A method's return side: whether the body has the FfiError channel, and the single value it produces (as a type), if any. A tuple return has no consumer yet.
fn method_return(method: &ImplItemFn) -> syn::Result<(bool, Option<(Type, shared::RetItem)>)> {
    let mut returns = shared::classify_returns(&method.sig.output)?;
    if returns.items.len() > 1 {
        return Err(syn::Error::new_spanned(
            &method.sig.output,
            "object methods return at most one value; a tuple return has no consumer yet",
        ));
    }
    let Some(item) = returns.items.pop() else {
        return Ok((returns.fallible, None));
    };
    let syn::ReturnType::Type(_, ty) = &method.sig.output else {
        unreachable!("a value-producing return has a type");
    };
    let payload = if returns.fallible {
        // classify_returns accepted Result<T, FfiError>, so the first generic argument is T.
        let Type::Path(path) = &**ty else {
            unreachable!("a fallible return is a Result path");
        };
        let segment = path
            .path
            .segments
            .last()
            .expect("a path has a last segment");
        let syn::PathArguments::AngleBracketed(args) = &segment.arguments else {
            unreachable!("Result carries its arguments");
        };
        match args.args.first() {
            Some(syn::GenericArgument::Type(payload)) => payload.clone(),
            _ => unreachable!("Result's first argument is its payload type"),
        }
    } else {
        (**ty).clone()
    };
    Ok((returns.fallible, Some((payload, item))))
}

/// Unit-only returns, for the kinds that produce nothing (destroy).
fn unit_return(method: &ImplItemFn) -> syn::Result<bool> {
    let (fallible, value) = method_return(method)?;
    if value.is_some() {
        return Err(syn::Error::new_spanned(
            &method.sig.output,
            "this kind of object method returns () or Result<(), FfiError>",
        ));
    }
    Ok(fallible)
}

/// The doc attributes of a method, to copy onto its synthesized free fn.
fn doc_attrs(attrs: &[Attribute]) -> Vec<Attribute> {
    attrs
        .iter()
        .filter(|attr| attr.path().is_ident("doc"))
        .cloned()
        .collect()
}

pub fn expand(attr: TokenStream, item: TokenStream) -> syn::Result<TokenStream> {
    let args = parse_object_args(attr)?;
    let mut block: ItemImpl = syn::parse2(item)?;
    if block.trait_.is_some() {
        return Err(syn::Error::new_spanned(
            &block,
            "#[buckminster_object] goes on an inherent impl, not a trait impl",
        ));
    }
    if !block.generics.params.is_empty() || block.generics.where_clause.is_some() {
        return Err(syn::Error::new_spanned(
            &block.generics,
            "#[buckminster_object] impls cannot be generic",
        ));
    }
    let Type::Path(impl_ty) = &*block.self_ty else {
        return Err(syn::Error::new_spanned(
            &block.self_ty,
            "#[buckminster_object] needs a plain type path as the impl type",
        ));
    };
    let impl_path = impl_ty.path.clone();

    let marker = &args.marker;
    let marker_ident = &marker
        .segments
        .last()
        .expect("a type path has at least one segment")
        .ident;
    // The handle parameter name, create's ret_name and the error-message noun: snake of the marker.
    let noun = shared::pascal_to_snake(&marker_ident.to_string());
    let handle_ident = format_ident!("{}", noun);
    let access = &args.access;
    let prefix = args.prefix.to_string();

    let object_docs = shared::docs_tokens(&shared::doc_lines(&block.attrs));

    let mut outputs: Vec<TokenStream> = Vec::new();
    let mut meta_methods: Vec<TokenStream> = Vec::new();

    for item in &mut block.items {
        let ImplItem::Fn(method) = item else {
            continue;
        };
        let (kind, mark_index) = classify_kind(method)?;
        if let Some(index) = mark_index {
            method.attrs.remove(index);
        }
        let method_ident = method.sig.ident.clone();
        let method_name = method_ident.to_string();
        let free_ident = format_ident!("{}_{}", prefix, method_name);
        let free_name = free_ident.to_string();
        let vis = method.vis.clone();
        let docs = doc_attrs(&method.attrs);
        let params = typed_params(method)?;

        // Wrapper bindings are double-underscored to avoid method parameters (a deliberate `__ctx` collision fails as a type error). The two plain names, which become C# parameter names, are fenced against instead, but only for the extra params copied into the export signature, since the method's own handle param legitimately carries the noun.
        let check_extra_names = |extra: &[MethodParam]| -> syn::Result<()> {
            for param in extra {
                if param.ident == "demesne" || param.ident == handle_ident {
                    return Err(syn::Error::new_spanned(
                        &param.ident,
                        format!(
                            "object method parameters may not be named `demesne` or `{noun}`: the wrapper's own parent and handle parameters take those names"
                        ),
                    ));
                }
            }
            Ok(())
        };

        let no_state_error = format!(
            "{free_name}: demesne {{:#x}} has no state for this object's module (it was never initialized there)"
        );
        let no_state_null = format!(
            "{free_name}: demesne {{:#x}} has no state for this object's module (it was never initialized there); returning the null handle"
        );
        let invalid_handle = format!("invalid {noun} handle {{:#x}}: {{why}}");

        match kind {
            Kind::Create { rust_only } => {
                if method.sig.receiver().is_some() {
                    return Err(syn::Error::new_spanned(
                        &method.sig,
                        "#[object(create)] fns take no self",
                    ));
                }
                let valid_return = match &method.sig.output {
                    syn::ReturnType::Type(_, ty) => match &**ty {
                        Type::Path(path) => path.path.segments.last().is_some_and(|segment| {
                            segment.ident == "Option"
                                && matches!(
                                    &segment.arguments,
                                    syn::PathArguments::AngleBracketed(inner) if inner.args.len() == 1
                                )
                        }),
                        _ => false,
                    },
                    syn::ReturnType::Default => false,
                };
                if !valid_return {
                    return Err(syn::Error::new_spanned(
                        &method.sig.output,
                        "#[object(create)] returns Option<Self>: Some(entry) to insert, None for the fail-soft null handle",
                    ));
                }
                let Some((_ctx, extra)) = params.split_first() else {
                    return Err(syn::Error::new_spanned(
                        &method.sig,
                        "#[object(create)] takes the ctx as its first parameter",
                    ));
                };
                check_extra_names(extra)?;
                if let Some(param) = params.iter().find(|param| !param.attrs.is_empty()) {
                    return Err(syn::Error::new_spanned(
                        &param.attrs[0],
                        "a create has no binding member, so nothing would read its #[buckminster(...)] annotations",
                    ));
                }
                let extra_decls: Vec<TokenStream> = extra
                    .iter()
                    .map(|param| {
                        let ident = &param.ident;
                        let ty = &param.ty;
                        quote!(#ident: #ty)
                    })
                    .collect();
                let extra_args: Vec<&Ident> = extra.iter().map(|param| &param.ident).collect();
                let item_tokens = quote! {
                    #(#docs)*
                    #vis fn #free_ident(
                        demesne: ::buckminster_core::rid::Rid<::buckminster_core::handle::Demesne>,
                        #(#extra_decls),*
                    ) -> ::core::result::Result<::buckminster_core::rid::Rid<#marker>, ::buckminster_core::ffi::FfiError> {
                        ::buckminster_core::demesne::with_demesne(demesne, |__d| {
                            ::buckminster_core::ffi::object_access_check(__d, #free_name)?;
                            let ::core::option::Option::Some((__registry, __ctx)) = #access(demesne, __d) else {
                                ::log::error!(#no_state_null, demesne.raw());
                                return Ok(::buckminster_core::rid::Rid::NULL);
                            };
                            let ::core::option::Option::Some(__entry) = #impl_path::#method_ident(__ctx #(, #extra_args)*) else {
                                return Ok(::buckminster_core::rid::Rid::NULL);
                            };
                            Ok(__registry.insert(__entry))
                        })
                    }
                };
                if rust_only {
                    outputs.push(item_tokens);
                } else {
                    let export_attr = quote!(ret_names(#handle_ident), member);
                    outputs.push(crate::export::expand(export_attr, item_tokens)?);
                    meta_methods.push(meta_method(&method_name, "Create", &free_name, false));
                }
            }
            Kind::Method { .. } | Kind::Getter | Kind::Consume => {
                let consume = matches!(kind, Kind::Consume);
                let getter = matches!(kind, Kind::Getter);
                let internal = matches!(kind, Kind::Method { internal: true });
                let receiver_ok = method.sig.receiver().is_some_and(|receiver| {
                    if consume {
                        receiver.reference.is_none()
                    } else {
                        receiver.reference.is_some() && receiver.mutability.is_some()
                    }
                });
                if !receiver_ok {
                    return Err(syn::Error::new_spanned(
                        &method.sig,
                        if consume {
                            "#[object(consume)] takes self by value (the entry is removed and dropped)"
                        } else {
                            "object methods take &mut self (self-by-value is #[object(consume)] or #[object(destroy)])"
                        },
                    ));
                }
                let (fallible, value) = method_return(method)?;
                if consume && fallible {
                    // The entry leaves the registry before the body runs (it takes self by value), so a body that fails would leave the native object gone while every binding still holds a live wrapper.
                    return Err(syn::Error::new_spanned(
                        &method.sig.output,
                        "#[object(consume)] bodies cannot fail: the entry is removed before the body runs, so validate what a consume needs elsewhere",
                    ));
                }
                if params.len() < 2 {
                    return Err(syn::Error::new_spanned(
                        &method.sig,
                        format!(
                            "object methods take (self, {noun}: Rid<{marker_ident}>, ctx, ...): the wrapper passes the resolved handle and the accessor's ctx"
                        ),
                    ));
                }
                if shared::rid_marker(&params[0].ty).is_none() {
                    return Err(syn::Error::new_spanned(
                        &params[0].ty,
                        format!(
                            "the first parameter after self is the object's own handle, Rid<{marker_ident}>"
                        ),
                    ));
                }
                if let Some(param) = params[..2].iter().find(|param| !param.attrs.is_empty()) {
                    return Err(syn::Error::new_spanned(
                        &param.attrs[0],
                        "the handle and ctx parameters take no #[buckminster(...)] annotations: the binding supplies them (a consume already ends the object itself)",
                    ));
                }
                let extra = &params[2..];
                check_extra_names(extra)?;
                if consume && let Some(param) = extra.iter().find(|param| !param.attrs.is_empty()) {
                    return Err(syn::Error::new_spanned(
                        &param.attrs[0],
                        "an #[object(consume)] takes no annotated parameters: it cannot fail, so it cannot hold up an all-or-none removal of its arguments",
                    ));
                }
                if internal && let Some(param) = extra.iter().find(|param| !param.attrs.is_empty())
                {
                    return Err(syn::Error::new_spanned(
                        &param.attrs[0],
                        "an #[object(internal)] method has no binding member, so nothing would read its #[buckminster(...)] annotations",
                    ));
                }
                if getter {
                    // A getter becomes a property in bindings: no arguments, and a plain value, never an object (a property handing out a fresh wrapper per read would make `a.X != a.X`).
                    if !extra.is_empty() {
                        return Err(syn::Error::new_spanned(
                            &method.sig,
                            "#[object(getter)] methods take no arguments beyond the handle and ctx",
                        ));
                    }
                    match &value {
                        Some((_, shared::RetItem::Scalar(_) | shared::RetItem::Mirror(_))) => {}
                        Some((ty, shared::RetItem::Rid(_))) => {
                            return Err(syn::Error::new_spanned(
                                ty,
                                "#[object(getter)] returns a scalar or enum value, not an object handle",
                            ));
                        }
                        None => {
                            return Err(syn::Error::new_spanned(
                                &method.sig,
                                "#[object(getter)] methods return a value",
                            ));
                        }
                    }
                }
                let extra_decls: Vec<TokenStream> = extra
                    .iter()
                    .map(|param| {
                        let ident = &param.ident;
                        let ty = &param.ty;
                        let attrs = &param.attrs;
                        quote!(#(#attrs)* #ident: #ty)
                    })
                    .collect();
                let extra_args: Vec<&Ident> = extra.iter().map(|param| &param.ident).collect();
                let resolve = if consume {
                    quote! {
                        let __entry = __registry.remove(#handle_ident).map_err(|why| ::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!(#invalid_handle, #handle_ident.raw())))?;
                    }
                } else {
                    quote! {
                        let __entry = __registry.try_get_mut(#handle_ident).map_err(|why| ::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!(#invalid_handle, #handle_ident.raw())))?;
                    }
                };
                let call = quote!(__entry.#method_ident(#handle_ident, __ctx #(, #extra_args)*));
                let (payload, dispatch) = match (&value, fallible) {
                    (None, true) => (quote!(()), call),
                    (None, false) => (quote!(()), quote!(#call; Ok(()))),
                    (Some((ty, _)), true) => (quote!(#ty), call),
                    (Some((ty, _)), false) => (quote!(#ty), quote!(Ok(#call))),
                };
                let item_tokens = quote! {
                    #(#docs)*
                    #vis fn #free_ident(
                        demesne: ::buckminster_core::rid::Rid<::buckminster_core::handle::Demesne>,
                        #handle_ident: ::buckminster_core::rid::Rid<#marker>,
                        #(#extra_decls),*
                    ) -> ::core::result::Result<#payload, ::buckminster_core::ffi::FfiError> {
                        ::buckminster_core::demesne::with_demesne(demesne, |__d| {
                            ::buckminster_core::ffi::object_access_check(__d, #free_name)?;
                            let ::core::option::Option::Some((__registry, __ctx)) = #access(demesne, __d) else {
                                return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!(#no_state_error, demesne.raw())));
                            };
                            #resolve
                            #dispatch
                        })
                    }
                };
                // A value's out-param is named for the method (`out_value` for `fn value`), which reads naturally in every binding.
                let export_attr = if value.is_some() {
                    quote!(ret_names(#method_ident), member)
                } else {
                    quote!(member)
                };
                outputs.push(crate::export::expand(export_attr, item_tokens)?);
                let role = if consume {
                    "Consume"
                } else if getter {
                    "Getter"
                } else {
                    "Method"
                };
                meta_methods.push(meta_method(&method_name, role, &free_name, internal));
            }
            Kind::Destroy => {
                let receiver_ok = method
                    .sig
                    .receiver()
                    .is_some_and(|receiver| receiver.reference.is_none());
                if !receiver_ok || !params.is_empty() {
                    return Err(syn::Error::new_spanned(
                        &method.sig,
                        "#[object(destroy)] is exactly `fn destroy(self)`: removal and the entry's Drop do the work",
                    ));
                }
                if unit_return(method)? {
                    return Err(syn::Error::new_spanned(
                        &method.sig.output,
                        "#[object(destroy)] cannot fail: removal already reported the lifecycle errors",
                    ));
                }
                let item_tokens = quote! {
                    #(#docs)*
                    #vis fn #free_ident(
                        demesne: ::buckminster_core::rid::Rid<::buckminster_core::handle::Demesne>,
                        #handle_ident: ::buckminster_core::rid::Rid<#marker>,
                    ) -> ::core::result::Result<(), ::buckminster_core::ffi::FfiError> {
                        ::buckminster_core::demesne::with_demesne(demesne, |__d| {
                            ::buckminster_core::ffi::object_access_check(__d, #free_name)?;
                            let ::core::option::Option::Some((__registry, _)) = #access(demesne, __d) else {
                                return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!(#no_state_error, demesne.raw())));
                            };
                            let __entry = __registry.remove(#handle_ident).map_err(|why| ::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!(#invalid_handle, #handle_ident.raw())))?;
                            __entry.#method_ident();
                            Ok(())
                        })
                    }
                };
                outputs.push(crate::export::expand(quote!(member), item_tokens)?);
                meta_methods.push(meta_method(&method_name, "Destroy", &free_name, false));
            }
        }
    }

    // A flag with a derived name, so there is no free string to drift.
    let cs_class = if args.cs_class {
        let class_name = shared::snake_to_pascal(&prefix);
        quote!(::core::option::Option::Some(#class_name))
    } else {
        quote!(::core::option::Option::None)
    };
    let cs_public = args.cs_public;
    let metadata = quote! {
        #[cfg(feature = "ffi-dump")]
        ::buckminster_core::ffi::inventory::submit! {
            ::buckminster_core::ffi::meta::MetaObject {
                crate_name: ::core::env!("CARGO_PKG_NAME"),
                name: <#marker as ::buckminster_core::ffi::meta::BuckminsterHandle>::NAME,
                docs: #object_docs,
                cs_class: #cs_class,
                cs_public: #cs_public,
                parent_crate: <::buckminster_core::handle::Demesne as ::buckminster_core::ffi::meta::BuckminsterHandle>::CRATE,
                parent_name: <::buckminster_core::handle::Demesne as ::buckminster_core::ffi::meta::BuckminsterHandle>::NAME,
                methods: &[#(#meta_methods),*],
            }
        }
    };

    Ok(quote! {
        #block

        #(#outputs)*

        #metadata
    })
}

fn meta_method(name: &str, kind: &str, export: &str, internal: bool) -> TokenStream {
    let kind = format_ident!("{}", kind);
    quote!(::buckminster_core::ffi::meta::MetaObjectMethod { name: #name, kind: ::buckminster_core::ffi::meta::MetaObjectKind::#kind, export: #export, internal: #internal })
}

#[cfg(test)]
mod tests {
    use proc_macro2::TokenStream;
    use quote::quote;

    // Assertions match proc-macro2's token stringification, like export.rs's tests.

    fn expand_string(attr: TokenStream, item: TokenStream) -> String {
        super::expand(attr, item)
            .expect("expansion should succeed")
            .to_string()
    }

    fn expand_err(attr: TokenStream, item: TokenStream) -> String {
        super::expand(attr, item)
            .expect_err("expansion should have been rejected")
            .to_string()
    }

    fn attr() -> TokenStream {
        quote!(
            prefix = render_widget,
            marker = crate::handle::Widget,
            access = crate::render::widget_children
        )
    }

    #[buckminster_test_support::test]
    fn method_wrapper_checks_access_resolves_with_reason_and_dispatches() {
        let expansion = expand_string(
            attr(),
            quote! {
                impl WidgetEntry {
                    fn resize(&mut self, widget: Rid<crate::handle::Widget>, ctx: WidgetCtx, width: u32) {}
                }
            },
        );
        assert!(
            expansion.contains("fn render_widget_resize"),
            "free fn name: {expansion}"
        );
        assert!(
            expansion.contains("extern \"C\" fn buckminster_render_widget_resize"),
            "the wrapper goes through the export expansion: {expansion}"
        );
        // The absolute path must resolve from a foreign consuming crate.
        assert!(
            expansion.contains(":: buckminster_core :: ffi :: object_access_check"),
            "the hook resolves through the stable ffi path: {expansion}"
        );
        // The access check runs before the accessor, so a wrong-thread failure reports as itself rather than as no-state or stale.
        let hook = expansion
            .find("object_access_check")
            .expect("hook call present");
        let accessor = expansion
            .find("widget_children")
            .expect("accessor call present");
        assert!(hook < accessor, "hook must run before the accessor");
        assert!(
            expansion.contains("try_get_mut (widget)"),
            "reason-bearing resolution: {expansion}"
        );
        assert!(
            expansion.contains("invalid widget handle"),
            "resolution failure text carries the noun: {expansion}"
        );
        assert!(
            expansion.contains("has no state for this object's module"),
            "no-state branch is a lifecycle error for methods: {expansion}"
        );
        assert!(
            expansion.contains("__entry . resize (widget , __ctx , width)"),
            "dispatch passes (rid, ctx, extras): {expansion}"
        );
        // An infallible method still yields Ok(()) from the wrapper.
        assert!(
            expansion.contains("__entry . resize (widget , __ctx , width) ; Ok (())"),
            "infallible dispatch tail: {expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn fallible_method_dispatch_is_the_tail_expression() {
        let expansion = expand_string(
            attr(),
            quote! {
                impl WidgetEntry {
                    fn poke(&mut self, widget: Rid<crate::handle::Widget>, ctx: WidgetCtx) -> Result<(), FfiError> {
                        Ok(())
                    }
                }
            },
        );
        assert!(
            expansion.contains("__entry . poke (widget , __ctx)"),
            "dispatch: {expansion}"
        );
        assert!(
            !expansion.contains("__entry . poke (widget , __ctx) ; Ok (())"),
            "a fallible method's Result IS the wrapper result: {expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn create_wrapper_fail_softs_to_null_on_both_branches_and_names_its_return() {
        let expansion = expand_string(
            attr(),
            quote! {
                impl WidgetEntry {
                    #[object(create)]
                    fn create(ctx: WidgetCtx, width: u32) -> Option<WidgetEntry> {
                        None
                    }
                }
            },
        );
        assert!(
            expansion.contains("(it was never initialized there); returning the null handle"),
            "no-state branch logs and returns null: {expansion}"
        );
        assert!(
            expansion.contains("Rid :: NULL"),
            "null-handle branches: {expansion}"
        );
        assert!(
            expansion.contains("WidgetEntry :: create (__ctx , width)"),
            "static dispatch: {expansion}"
        );
        assert!(
            expansion.contains("__registry . insert (__entry)"),
            "insert on Some: {expansion}"
        );
        // The ret_names injection: the out-param and the C# named return both carry the marker's snake name.
        assert!(
            expansion.contains("out_widget"),
            "out param named after the marker: {expansion}"
        );
        assert!(
            expansion.contains("MetaReturn { name : \"widget\""),
            "return name recorded: {expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn rust_only_create_emits_no_extern_and_no_export_metadata() {
        let expansion = expand_string(
            attr(),
            quote! {
                impl WidgetEntry {
                    #[object(create(rust_only))]
                    pub fn create(ctx: WidgetCtx, anything: NotFfi) -> Option<WidgetEntry> {
                        None
                    }
                }
            },
        );
        assert!(
            expansion.contains("pub fn render_widget_create"),
            "the free fn inherits the method's visibility: {expansion}"
        );
        assert!(
            !expansion.contains("extern \"C\""),
            "no extern wrapper: {expansion}"
        );
        assert!(
            !expansion.contains("MetaExport"),
            "no export metadata: {expansion}"
        );
        assert!(
            expansion.contains("methods : & []"),
            "a rust_only create is absent from the join table: {expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn consume_and_destroy_remove_the_entry() {
        let expansion = expand_string(
            attr(),
            quote! {
                impl WidgetEntry {
                    #[object(consume)]
                    fn submit(self, widget: Rid<crate::handle::Widget>, ctx: WidgetCtx) {}

                    #[object(destroy)]
                    fn destroy(self) {}
                }
            },
        );
        assert!(
            expansion.contains("__registry . remove (widget)"),
            "removal-based resolution: {expansion}"
        );
        assert!(
            expansion.contains("__entry . submit (widget , __ctx)"),
            "consume dispatch: {expansion}"
        );
        assert!(
            expansion.contains("__entry . destroy ()"),
            "destroy dispatch (the entry's Drop does the release): {expansion}"
        );
        // Every generated wrapper calls the hook: two methods here, two hook calls.
        assert_eq!(
            expansion.matches("object_access_check").count(),
            2,
            "one hook call per wrapper: {expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn join_table_records_kinds_exports_and_the_parent() {
        let expansion = expand_string(
            attr(),
            quote! {
                impl WidgetEntry {
                    fn resize(&mut self, widget: Rid<crate::handle::Widget>, ctx: WidgetCtx) {}

                    #[object(destroy)]
                    fn destroy(self) {}
                }
            },
        );
        assert!(
            expansion.contains("MetaObjectKind :: Method"),
            "method kind: {expansion}"
        );
        assert!(
            expansion.contains("MetaObjectKind :: Destroy"),
            "destroy kind: {expansion}"
        );
        assert!(
            expansion.contains("export : \"render_widget_resize\""),
            "join to the export name: {expansion}"
        );
        assert!(
            expansion.contains(
                "< :: buckminster_core :: handle :: Demesne as :: buckminster_core :: ffi :: meta :: BuckminsterHandle > :: NAME"
            ),
            "parent identity via the handle trait, not stringification: {expansion}"
        );
        assert!(
            expansion.contains("cs_class : :: core :: option :: Option :: None"),
            "no C# class until the flag exists: {expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn cs_class_flag_derives_the_class_name_from_the_prefix() {
        let expansion = expand_string(
            quote!(
                prefix = render_widget,
                marker = crate::handle::Widget,
                access = crate::render::widget_children,
                cs_class
            ),
            quote! {
                impl WidgetEntry {
                    #[object(destroy)]
                    fn destroy(self) {}
                }
            },
        );
        assert!(
            expansion.contains("cs_class : :: core :: option :: Option :: Some (\"RenderWidget\")"),
            "derived class name: {expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn value_returning_methods_return_through_an_out_param_named_for_the_method() {
        let expansion = expand_string(
            attr(),
            quote! {
                impl WidgetEntry {
                    fn size(&mut self, widget: Rid<crate::handle::Widget>, ctx: WidgetCtx) -> Result<u32, FfiError> {
                        Ok(0)
                    }
                }
            },
        );
        assert!(
            expansion.contains("Result < u32 , :: buckminster_core :: ffi :: FfiError >"),
            "the wrapper returns the method's value: {expansion}"
        );
        assert!(
            expansion.contains("out_size"),
            "the out-param is named for the method: {expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn extra_params_may_not_take_the_wrapper_names() {
        let error = expand_err(
            attr(),
            quote! {
                impl WidgetEntry {
                    fn resize(&mut self, widget: Rid<crate::handle::Widget>, ctx: WidgetCtx, demesne: u32) {}
                }
            },
        );
        assert!(
            error.contains("may not be named"),
            "the wrapper's own parameter names are reserved: {error}"
        );
    }
}
