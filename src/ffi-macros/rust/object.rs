//! #[buckminster_object] expansion: the third generator mode -- Rust owns the object, C# calls in. On an inherent impl of a child-object entry type, each method gains a synthesized demesne-scoped free fn (access check -> child accessor -> handle resolution -> dispatch), fed through the #[buckminster_export] expansion so the extern wrapper, raw signature, and dump metadata come out exactly as a hand-written export would; one MetaObject record joins the methods to their exports for the C# class emitter.
//!
//! The parent is hardcoded to Demesne: every object in the corpus is a demesne child, and generalizing the parent story (a second scope-entry beside with_demesne, a parametric no-state message) is deferred until a second parent kind exists. The no-state error text says "render state" for the same reason -- the one accessor family today is the RLL's.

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
}

fn parse_object_args(attr: TokenStream) -> syn::Result<ObjectArgs> {
    let mut prefix: Option<Ident> = None;
    let mut marker: Option<syn::Path> = None;
    let mut access: Option<syn::Path> = None;
    let mut cs_class = false;
    let metas: Punctuated<Meta, Token![,]> =
        syn::parse::Parser::parse2(Punctuated::parse_terminated, attr)?;
    for meta in metas {
        if let Meta::Path(path) = &meta
            && path.is_ident("cs_class")
        {
            cs_class = true;
            continue;
        }
        let Meta::NameValue(pair) = &meta else {
            return Err(syn::Error::new_spanned(
                meta,
                "unsupported argument: expected `prefix = <ident>`, `marker = <path>`, `access = <path>`, or the `cs_class` flag",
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
    })
}

enum Kind {
    Create { rust_only: bool },
    Method,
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
                    "unsupported #[object(...)] kind: expected `create`, `create(rust_only)`, `consume`, or `destroy`",
                ));
            }
        };
        found = Some((kind, index));
    }
    match found {
        Some((kind, index)) => Ok((kind, Some(index))),
        None => {
            // No mark: the ordinary method shape, which must take &mut self (a &self method has no consumer, and a missing receiver means a forgotten mark).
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
            Ok((Kind::Method, None))
        }
    }
}

/// One parameter after the receiver: its ident and declared type, as written.
struct MethodParam {
    ident: Ident,
    ty: Type,
}

fn typed_params(method: &ImplItemFn) -> syn::Result<Vec<MethodParam>> {
    let mut params = Vec::new();
    for input in &method.sig.inputs {
        let FnArg::Typed(typed) = input else {
            continue;
        };
        let Pat::Ident(pat) = &*typed.pat else {
            return Err(syn::Error::new_spanned(
                &typed.pat,
                "object method parameters must be plain identifiers",
            ));
        };
        params.push(MethodParam {
            ident: pat.ident.clone(),
            ty: (*typed.ty).clone(),
        });
    }
    Ok(params)
}

/// Method returns are unit-only for now, plain or `Result<(), FfiError>`; a value-returning method has no consumer yet.
fn unit_return(method: &ImplItemFn) -> syn::Result<bool> {
    let returns = shared::classify_returns(&method.sig.output)?;
    if !returns.items.is_empty() {
        return Err(syn::Error::new_spanned(
            &method.sig.output,
            "object methods returning values have no consumer yet; return () or Result<(), FfiError>",
        ));
    }
    Ok(returns.fallible)
}

/// The doc attributes of a method, to copy onto its synthesized free fn (whose #[buckminster_export] expansion records them for the C# docs).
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
    // The handle parameter name (and create's ret_names): snake of the marker, e.g. Surface -> surface. The object noun in error messages is the same word.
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

        // Binding names the wrapper introduces are double-underscored, keeping them out of any plausible method parameter's way (a deliberate `__ctx` extra would still collide, and fails as a type error); the two names that MUST be plain (they become C# parameter names) are fenced against instead -- but only for the EXTRA params that get copied into the export signature, since the method's own handle param legitimately carries the noun.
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

        let no_state_error = format!("{free_name}: demesne {{:#x}} has no render state");
        let no_state_null =
            format!("{free_name}: demesne {{:#x}} has no render state; returning the null handle");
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
                    let export_attr = quote!(ret_names(#handle_ident));
                    outputs.push(crate::export::expand(export_attr, item_tokens)?);
                    meta_methods.push(meta_method(&method_name, "Create", &free_name));
                }
            }
            Kind::Method | Kind::Consume => {
                let consume = matches!(kind, Kind::Consume);
                if consume {
                    let receiver_ok = method
                        .sig
                        .receiver()
                        .is_some_and(|receiver| receiver.reference.is_none());
                    if !receiver_ok {
                        return Err(syn::Error::new_spanned(
                            &method.sig,
                            "#[object(consume)] takes self by value (the entry is removed and dropped)",
                        ));
                    }
                }
                let fallible = unit_return(method)?;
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
                let extra = &params[2..];
                check_extra_names(extra)?;
                let extra_decls: Vec<TokenStream> = extra
                    .iter()
                    .map(|param| {
                        let ident = &param.ident;
                        let ty = &param.ty;
                        quote!(#ident: #ty)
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
                let dispatch = if fallible {
                    quote! {
                        __entry.#method_ident(#handle_ident, __ctx #(, #extra_args)*)
                    }
                } else {
                    quote! {
                        __entry.#method_ident(#handle_ident, __ctx #(, #extra_args)*);
                        Ok(())
                    }
                };
                let item_tokens = quote! {
                    #(#docs)*
                    #vis fn #free_ident(
                        demesne: ::buckminster_core::rid::Rid<::buckminster_core::handle::Demesne>,
                        #handle_ident: ::buckminster_core::rid::Rid<#marker>,
                        #(#extra_decls),*
                    ) -> ::core::result::Result<(), ::buckminster_core::ffi::FfiError> {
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
                outputs.push(crate::export::expand(TokenStream::new(), item_tokens)?);
                meta_methods.push(meta_method(
                    &method_name,
                    if consume { "Consume" } else { "Method" },
                    &free_name,
                ));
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
                outputs.push(crate::export::expand(TokenStream::new(), item_tokens)?);
                meta_methods.push(meta_method(&method_name, "Destroy", &free_name));
            }
        }
    }

    // The derived class name removes a drift-capable free string: cs_class is a flag, and the name is Pascal(prefix) -- render_surface -> RenderSurface.
    let cs_class = if args.cs_class {
        let class_name = shared::snake_to_pascal(&prefix);
        quote!(::core::option::Option::Some(#class_name))
    } else {
        quote!(::core::option::Option::None)
    };
    let metadata = quote! {
        #[cfg(feature = "ffi-dump")]
        ::buckminster_core::ffi::inventory::submit! {
            ::buckminster_core::ffi::meta::MetaObject {
                crate_name: ::core::env!("CARGO_PKG_NAME"),
                name: <#marker as ::buckminster_core::ffi::meta::BuckminsterHandle>::NAME,
                docs: #object_docs,
                cs_class: #cs_class,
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

fn meta_method(name: &str, kind: &str, export: &str) -> TokenStream {
    let kind = format_ident!("{}", kind);
    quote!(::buckminster_core::ffi::meta::MetaObjectMethod { name: #name, kind: ::buckminster_core::ffi::meta::MetaObjectKind::#kind, export: #export })
}

#[cfg(test)]
mod tests {
    use proc_macro2::TokenStream;
    use quote::quote;

    // These tests pin the wrapper shapes the conversion relies on -- hook-first ordering, the fail-soft create branches, reason-bearing handle resolution, removal for consume/destroy -- plus the join-table metadata the C# class emitter consumes. Assertions match proc-macro2's token stringification, like export.rs's tests.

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

    #[test]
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
        // The absolute path is the load-bearing property: it must resolve from a foreign consuming crate.
        assert!(
            expansion.contains(":: buckminster_core :: ffi :: object_access_check"),
            "the hook resolves through the stable ffi path: {expansion}"
        );
        // Hook-first ordering: the access check runs before the accessor, so a future wrong-thread failure reports as itself rather than as no-state or stale.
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
            expansion.contains("has no render state"),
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

    #[test]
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

    #[test]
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
            expansion.contains("has no render state; returning the null handle"),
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

    #[test]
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

    #[test]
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

    #[test]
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

    #[test]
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

    #[test]
    fn value_returning_methods_are_rejected() {
        let error = expand_err(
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
            error.contains("no consumer yet"),
            "value returns are fenced: {error}"
        );
    }

    #[test]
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
