//! #[buckminster_export] expansion: the idiomatic fn stays untouched; alongside it lands the `extern "C" buckminster_*` wrapper and, under the exporting crate's ffi-dump feature, the inventory metadata.

use proc_macro2::TokenStream;
use quote::{format_ident, quote};
use syn::{FnArg, Ident, ItemFn, Pat, Type};

use crate::shared::{self, Elem, ParamKind, RetItem, Scalar};

/// Everything the expansion accumulates per raw extern parameter.
struct RawParam {
    decl: TokenStream,
    meta: TokenStream,
    is_pointer: bool,
}

pub fn expand(attr: TokenStream, item: TokenStream) -> syn::Result<TokenStream> {
    let args = shared::parse_args(
        attr,
        &[
            "audience",
            "ret_names",
            "on",
            "member",
            "access",
            "experimental",
        ],
    )?;
    // The tag goes on the member a placed export generates; an unplaced export generates no public member, so its hand-written caller carries the tag instead.
    if args.experimental.is_some() && args.on.is_none() {
        return Err(syn::Error::new(
            proc_macro2::Span::call_site(),
            "`experimental` tags the member a placed export generates (`on = <Root>, name = <member>`); an unplaced export has none, so tag its hand-written C# caller with [Experimental] instead",
        ));
    }
    let mut func: ItemFn = syn::parse2(item)?;
    if args.access.is_some() || args.scope.is_some() {
        return expand_accessed(&args, func);
    }
    // Parameter annotations first, stripped from the fn that is re-emitted (Rust rejects unknown attributes on parameters).
    let mut param_attrs: Vec<shared::ParamAttrs> = Vec::new();
    for input in &mut func.sig.inputs {
        if let FnArg::Typed(typed) = input {
            param_attrs.push(shared::take_param_attrs(&mut typed.attrs)?);
        }
    }

    let sig = &func.sig;
    if !sig.generics.params.is_empty() || sig.generics.where_clause.is_some() {
        return Err(syn::Error::new_spanned(
            &sig.generics,
            "#[buckminster_export] fns cannot be generic",
        ));
    }
    if sig.constness.is_some()
        || sig.asyncness.is_some()
        || sig.unsafety.is_some()
        || sig.abi.is_some()
        || sig.variadic.is_some()
    {
        return Err(syn::Error::new_spanned(
            sig,
            "#[buckminster_export] fns are plain safe Rust fns",
        ));
    }

    let fn_name = sig.ident.clone();
    let name_str = fn_name.to_string();
    let symbol = format_ident!("buckminster_{}", fn_name);
    let symbol_str = symbol.to_string();

    // Returns first: they decide the out-param tail and the ret_names requirement.
    let shared::Returns {
        items: returns,
        fallible,
    } = shared::classify_returns(&sig.output)?;
    let ret_names: Vec<Ident> = match &args.ret_names {
        None if returns.is_empty() => Vec::new(),
        None if returns.len() == 1 => vec![format_ident!("value")],
        None => {
            return Err(syn::Error::new_spanned(
                &sig.output,
                "tuple returns require #[buckminster_export(ret_names(...))] so out-params and the C# named tuple get real names",
            ));
        }
        Some(names) => {
            if returns.is_empty() {
                return Err(syn::Error::new_spanned(
                    &sig.output,
                    "ret_names(...) given but the fn returns no value",
                ));
            }
            if names.len() != returns.len() {
                return Err(syn::Error::new_spanned(
                    &sig.output,
                    format!(
                        "ret_names(...) names {} values but the fn returns {}",
                        names.len(),
                        returns.len()
                    ),
                ));
            }
            names.clone()
        }
    };

    let mut raw_params: Vec<RawParam> = Vec::new();
    let mut preludes: Vec<TokenStream> = Vec::new();
    let mut call_args: Vec<Ident> = Vec::new();
    let mut meta_params: Vec<TokenStream> = Vec::new();
    let mut assertions: Vec<TokenStream> = Vec::new();

    for (input, attrs) in
        sig.inputs.iter().zip(
            param_attrs
                .iter()
                .chain(std::iter::repeat(&shared::ParamAttrs {
                    default: None,
                    consumes: false,
                    bytes_of: false,
                })),
        )
    {
        let FnArg::Typed(typed) = input else {
            return Err(syn::Error::new_spanned(
                input,
                "#[buckminster_export] fns take no self",
            ));
        };
        let Pat::Ident(pat) = &*typed.pat else {
            return Err(syn::Error::new_spanned(
                &typed.pat,
                "#[buckminster_export] parameters must be plain identifiers",
            ));
        };
        let name = pat.ident.clone();
        let name_string = shared::ident_name(&name);
        let kind = shared::classify_param(&typed.ty)?;
        call_args.push(name.clone());
        let param_default = match &attrs.default {
            None => quote!(::core::option::Option::None),
            Some(value) if matches!(kind, ParamKind::SliceIn(_)) => {
                if !matches!(value, syn::Expr::Array(array) if array.elems.is_empty()) {
                    return Err(syn::Error::new_spanned(
                        value,
                        "a slice parameter's default is `[]`, the empty slice",
                    ));
                }
                quote!(::core::option::Option::Some(
                    ::buckminster_core::ffi::meta::MetaDefault::Empty
                ))
            }
            Some(value) => {
                if !matches!(kind, ParamKind::Scalar(_) | ParamKind::EnumVal(_)) {
                    return Err(syn::Error::new_spanned(
                        value,
                        "defaults go on scalar, enum and slice parameters only (an Option parameter is already absent when omitted)",
                    ));
                }
                let (meta, check) = shared::default_tokens(value, &typed.ty)?;
                assertions.push(check);
                quote!(::core::option::Option::Some(#meta))
            }
        };
        if attrs.consumes && !matches!(kind, ParamKind::Rid(_) | ParamKind::SliceIn(Elem::Rid(_))) {
            return Err(syn::Error::new_spanned(
                &typed.ty,
                "`consumes` goes on a Rid or &[Rid] parameter: it says a successful call removes the objects passed",
            ));
        }
        let param_consumes = attrs.consumes;
        if attrs.bytes_of && !matches!(kind, ParamKind::SliceIn(Elem::Scalar(Scalar::U8))) {
            return Err(syn::Error::new_spanned(
                &typed.ty,
                "`bytes_of` goes on a `&[u8]` input: it says the bytes are a view of any plain data",
            ));
        }
        let param_bytes_of = attrs.bytes_of;
        // Annotations describe a binding member: an object method (which marks its wrapper `member`) or a placed export. Anywhere else nothing reads them.
        if (attrs.default.is_some() || attrs.consumes || attrs.bytes_of)
            && !args.member
            && args.on.is_none()
        {
            return Err(syn::Error::new_spanned(
                &typed.ty,
                "#[buckminster(...)] parameter annotations describe a binding member, and this export has none; place it with `on = <Root>, name = <member>`",
            ));
        }
        // Removal belongs to a generated wrapper (an object member's, or an access-owning placed export's), never to a hand-written body.
        if attrs.consumes && !args.member {
            return Err(syn::Error::new_spanned(
                &typed.ty,
                "a placed export consumes only through a generated wrapper: add `access = <accessor>` and write the parameter as the entry type the body receives",
            ));
        }

        match &kind {
            ParamKind::Scalar(scalar) => {
                let raw_ty = scalar.raw_tokens();
                let raw_scalar = scalar.raw_meta_tokens();
                let sem_scalar = scalar.meta_tokens();
                raw_params.push(RawParam {
                    decl: quote!(#name: #raw_ty),
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #name_string, ty: ::buckminster_core::ffi::meta::MetaRawType::Scalar { scalar: #raw_scalar } }),
                    is_pointer: false,
                });
                if *scalar == Scalar::Bool {
                    preludes.push(quote!(let #name = #name != 0;));
                }
                meta_params.push(quote!(::buckminster_core::ffi::meta::MetaParam { name: #name_string, default: #param_default, consumes: #param_consumes, bytes_of: #param_bytes_of, ty: ::buckminster_core::ffi::meta::MetaType::Scalar { scalar: #sem_scalar } }));
            }
            ParamKind::Rid(marker) => {
                raw_params.push(RawParam {
                    decl: quote!(#name: u64),
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #name_string, ty: ::buckminster_core::ffi::meta::MetaRawType::Scalar { scalar: ::buckminster_core::ffi::meta::MetaScalar::U64 } }),
                    is_pointer: false,
                });
                // Naming the real Rid type makes an unrelated local Rid fail the build; the turbofish marker does the same for a wrong-subsystem handle.
                preludes.push(
                    quote!(let #name = ::buckminster_core::rid::Rid::<#marker>::from_raw(#name);),
                );
                meta_params.push(quote!(::buckminster_core::ffi::meta::MetaParam { name: #name_string, default: #param_default, consumes: #param_consumes, bytes_of: #param_bytes_of, ty: ::buckminster_core::ffi::meta::MetaType::Rid { crate_name: <#marker as ::buckminster_core::ffi::meta::BuckminsterHandle>::CRATE, name: <#marker as ::buckminster_core::ffi::meta::BuckminsterHandle>::NAME } }));
            }
            ParamKind::EnumVal(path) => {
                // The type authors the rejection message; the glue says where the value arrived.
                let message_prefix = format!("{symbol_str}: {name_string}:");
                raw_params.push(RawParam {
                    decl: quote!(#name: <#path as ::buckminster_core::ffi::BuckminsterRepr>::Repr),
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #name_string, ty: ::buckminster_core::ffi::meta::MetaRawType::EnumRepr { crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME } }),
                    is_pointer: false,
                });
                preludes.push(quote! {
                    let #name = match <#path as ::buckminster_core::ffi::BuckminsterRepr>::buckminster_from_raw(#name) {
                        Ok(value) => value,
                        Err(error) => {
                            return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!("{} {}", #message_prefix, error)));
                        }
                    };
                });
                assertions.push(shared::mirror_assertion(path));
                meta_params.push(quote!(::buckminster_core::ffi::meta::MetaParam { name: #name_string, default: #param_default, consumes: #param_consumes, bytes_of: #param_bytes_of, ty: ::buckminster_core::ffi::meta::MetaType::Mirror { crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME } }));
            }
            ParamKind::Option(inner) => {
                let present = format_ident!("{}_present", name);
                let present_string = present.to_string();
                let message_prefix = format!("{symbol_str}: {name_string}:");
                raw_params.push(RawParam {
                    decl: quote!(#present: u8),
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #present_string, ty: ::buckminster_core::ffi::meta::MetaRawType::Scalar { scalar: ::buckminster_core::ffi::meta::MetaScalar::U8 } }),
                    is_pointer: false,
                });
                let (raw_decl, raw_meta, convert, inner_meta) = match inner {
                    shared::OptionInner::Scalar(scalar) => {
                        let raw_ty = scalar.raw_tokens();
                        let raw_scalar = scalar.raw_meta_tokens();
                        let sem_scalar = scalar.meta_tokens();
                        let convert = if *scalar == Scalar::Bool {
                            quote!(#name != 0)
                        } else {
                            quote!(#name)
                        };
                        (
                            quote!(#name: #raw_ty),
                            quote!(::buckminster_core::ffi::meta::MetaRawType::Scalar { scalar: #raw_scalar }),
                            convert,
                            quote!(::buckminster_core::ffi::meta::MetaType::Scalar { scalar: #sem_scalar }),
                        )
                    }
                    shared::OptionInner::EnumVal(path) => {
                        assertions.push(shared::mirror_assertion(path));
                        (
                            quote!(#name: <#path as ::buckminster_core::ffi::BuckminsterRepr>::Repr),
                            quote!(::buckminster_core::ffi::meta::MetaRawType::EnumRepr { crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME }),
                            quote! {
                                match <#path as ::buckminster_core::ffi::BuckminsterRepr>::buckminster_from_raw(#name) {
                                    Ok(value) => value,
                                    Err(error) => {
                                        return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!("{} {}", #message_prefix, error)));
                                    }
                                }
                            },
                            quote!(::buckminster_core::ffi::meta::MetaType::Mirror { crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME }),
                        )
                    }
                };
                raw_params.push(RawParam {
                    decl: raw_decl,
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #name_string, ty: #raw_meta }),
                    is_pointer: false,
                });
                // The absent arm never reads the value: a binding may pass anything there (C# passes default(T)).
                preludes.push(quote! {
                    let #name = match #present {
                        0 => ::core::option::Option::None,
                        1 => ::core::option::Option::Some(#convert),
                        other => {
                            return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!("{} invalid presence byte {}", #message_prefix, other)));
                        }
                    };
                });
                meta_params.push(quote!(::buckminster_core::ffi::meta::MetaParam { name: #name_string, default: #param_default, consumes: #param_consumes, bytes_of: #param_bytes_of, ty: ::buckminster_core::ffi::meta::MetaType::Option { inner: &#inner_meta } }));
            }
            ParamKind::Descriptor(ty) => {
                // The arena lives only for the call, so the descriptor's borrows must too: `'static` would hand the body strings into a buffer the caller frees on return.
                let mut lifetimes_ok = true;
                if let syn::Type::Path(path) = &ty
                    && let Some(segment) = path.path.segments.last()
                    && let syn::PathArguments::AngleBracketed(args) = &segment.arguments
                {
                    for arg in &args.args {
                        if let syn::GenericArgument::Lifetime(lifetime) = arg
                            && lifetime.ident != "_"
                        {
                            lifetimes_ok = false;
                        }
                    }
                }
                if !lifetimes_ok {
                    return Err(syn::Error::new_spanned(
                        ty,
                        "a descriptor parameter is written with `'_`: it borrows the call's arena, which outlives nothing",
                    ));
                }
                let ptr = format_ident!("{}_ptr", name);
                let len = format_ident!("{}_len", name);
                let ptr_string = ptr.to_string();
                let len_string = len.to_string();
                let message =
                    format!("{symbol_str}: {name_string}: null arena with nonzero length");
                let error_prefix = format!("{symbol_str}: {name_string}:");
                raw_params.push(RawParam {
                    decl: quote!(#ptr: *const u8),
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #ptr_string, ty: ::buckminster_core::ffi::meta::MetaRawType::ConstPtrScalar { scalar: ::buckminster_core::ffi::meta::MetaScalar::U8 } }),
                    is_pointer: true,
                });
                raw_params.push(RawParam {
                    decl: quote!(#len: usize),
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #len_string, ty: ::buckminster_core::ffi::meta::MetaRawType::Scalar { scalar: ::buckminster_core::ffi::meta::MetaScalar::USize } }),
                    is_pointer: false,
                });
                // The arena is the one caller-chosen pointer; every reference inside it is a bounds-checked offset (core's ffi/desc.rs).
                preludes.push(quote! {
                    let #name: &[u8] = if #len == 0 {
                        &[]
                    } else if #ptr.is_null() {
                        return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, #message));
                    } else {
                        unsafe { ::std::slice::from_raw_parts(#ptr, #len) }
                    };
                    let #name: #ty = ::buckminster_core::ffi::desc::decode_root(#name).map_err(|error| ::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!("{} {}", #error_prefix, error)))?;
                });
                let named = crate::descriptor::static_type(ty);
                assertions.push(quote! {
                    const _: fn() = || {
                        fn __is_descriptor<T: ::buckminster_core::ffi::desc::BuckminsterDescriptor<'static>>() {}
                        __is_descriptor::<#named>();
                    };
                });
                meta_params.push(quote!(::buckminster_core::ffi::meta::MetaParam { name: #name_string, default: #param_default, consumes: #param_consumes, bytes_of: #param_bytes_of, ty: ::buckminster_core::ffi::meta::MetaType::Descriptor { crate_name: <#named as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#named as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME } }));
            }
            ParamKind::Str => {
                let ptr = format_ident!("{}_ptr", name);
                let len = format_ident!("{}_len", name);
                let ptr_string = ptr.to_string();
                let len_string = len.to_string();
                let context = format!("{symbol_str}: {name_string}");
                raw_params.push(RawParam {
                    decl: quote!(#ptr: *const u8),
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #ptr_string, ty: ::buckminster_core::ffi::meta::MetaRawType::ConstPtrScalar { scalar: ::buckminster_core::ffi::meta::MetaScalar::U8 } }),
                    is_pointer: true,
                });
                raw_params.push(RawParam {
                    decl: quote!(#len: usize),
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #len_string, ty: ::buckminster_core::ffi::meta::MetaRawType::Scalar { scalar: ::buckminster_core::ffi::meta::MetaScalar::USize } }),
                    is_pointer: false,
                });
                preludes.push(quote! {
                    let #name = unsafe { ::buckminster_core::ffi::utf8_arg(#ptr, #len, #context) }?;
                });
                meta_params.push(quote!(::buckminster_core::ffi::meta::MetaParam { name: #name_string, default: #param_default, consumes: #param_consumes, bytes_of: #param_bytes_of, ty: ::buckminster_core::ffi::meta::MetaType::Str }));
            }
            ParamKind::SliceIn(elem) | ParamKind::SliceOut(elem) => {
                let out = matches!(kind, ParamKind::SliceOut(_));
                let elem_ty = elem.rust_tokens();
                let elem_meta = elem.meta_tokens();
                let ptr = format_ident!("{}_ptr", name);
                let count = if out {
                    format_ident!("{}_cap", name)
                } else {
                    format_ident!("{}_len", name)
                };
                let ptr_string = ptr.to_string();
                let count_string = count.to_string();
                let message =
                    format!("{symbol_str}: {name_string}: null pointer with nonzero length");
                let ptr_meta = match (out, elem) {
                    (false, Elem::Scalar(scalar)) => {
                        let scalar = scalar.raw_meta_tokens();
                        quote!(::buckminster_core::ffi::meta::MetaRawType::ConstPtrScalar { scalar: #scalar })
                    }
                    (true, Elem::Scalar(scalar)) => {
                        let scalar = scalar.raw_meta_tokens();
                        quote!(::buckminster_core::ffi::meta::MetaRawType::MutPtrScalar { scalar: #scalar })
                    }
                    (false, Elem::Mirror(path)) => {
                        quote!(::buckminster_core::ffi::meta::MetaRawType::ConstPtrMirror { crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME })
                    }
                    (true, Elem::Mirror(path)) => {
                        quote!(::buckminster_core::ffi::meta::MetaRawType::MutPtrMirror { crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME })
                    }
                    (false, Elem::Rid(_)) => {
                        quote!(::buckminster_core::ffi::meta::MetaRawType::ConstPtrScalar {
                            scalar: ::buckminster_core::ffi::meta::MetaScalar::U64
                        })
                    }
                    (true, Elem::Rid(_)) => {
                        unreachable!("&mut [Rid] is rejected at classification")
                    }
                };
                // A Rid element crosses as its u64 (Rid is repr(transparent)), and the slice forms over the cast pointer.
                let raw_elem_ty = match elem {
                    Elem::Rid(_) => quote!(u64),
                    _ => elem_ty.clone(),
                };
                let ptr_decl = if out {
                    quote!(#ptr: *mut #raw_elem_ty)
                } else {
                    quote!(#ptr: *const #raw_elem_ty)
                };
                raw_params.push(RawParam {
                    decl: ptr_decl,
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #ptr_string, ty: #ptr_meta }),
                    is_pointer: true,
                });
                raw_params.push(RawParam {
                    decl: quote!(#count: usize),
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #count_string, ty: ::buckminster_core::ffi::meta::MetaRawType::Scalar { scalar: ::buckminster_core::ffi::meta::MetaScalar::USize } }),
                    is_pointer: false,
                });
                if out {
                    // Deliberately unvalidated: an out-buffer's contents are nobody's promise, and validating would reject C#'s zero-filled stackalloc for an element enum without a 0 variant. A zero-filled bool element would pass (0 is a valid bool), but no caller promises zero-fill, so bools share the hole. That leaves from_raw_parts_mut over uninitialized enum- or bool-bearing elements as an unclosed hole with no consumer (the emitter stubs mirror slices), written down here rather than papered over.
                    preludes.push(quote! {
                        let #name: &mut [#elem_ty] = if #count == 0 {
                            &mut []
                        } else if #ptr.is_null() {
                            return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, #message));
                        } else {
                            unsafe { ::std::slice::from_raw_parts_mut(#ptr, #count) }
                        };
                    });
                } else {
                    // Every element validates on the raw pointer before the slice forms, because from_raw_parts already asserts every element is a valid T.
                    let validate = match elem.mirror_path() {
                        Some(path) => {
                            let validate_prefix = format!("{symbol_str}: {name_string}:");
                            quote! {
                                for index in 0..#count {
                                    unsafe { <#path as ::buckminster_core::ffi::BuckminsterValidate>::buckminster_validate_raw(#ptr.add(index)) }.map_err(|error| ::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!("{} [{}]: {}", #validate_prefix, index, error)))?;
                                }
                            }
                        }
                        None => quote!(),
                    };
                    preludes.push(quote! {
                        let #name: &[#elem_ty] = if #count == 0 {
                            &[]
                        } else if #ptr.is_null() {
                            return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, #message));
                        } else {
                            #validate
                            unsafe { ::std::slice::from_raw_parts(#ptr.cast::<#elem_ty>(), #count) }
                        };
                    });
                }
                if let Some(path) = elem.mirror_path() {
                    assertions.push(shared::mirror_assertion(path));
                }
                let meta_ty = if out {
                    quote!(::buckminster_core::ffi::meta::MetaType::SliceOut { elem: &#elem_meta })
                } else {
                    quote!(::buckminster_core::ffi::meta::MetaType::SliceIn { elem: &#elem_meta })
                };
                meta_params.push(
                    quote!(::buckminster_core::ffi::meta::MetaParam { name: #name_string, default: #param_default, consumes: #param_consumes, bytes_of: #param_bytes_of, ty: #meta_ty }),
                );
            }
            ParamKind::MirrorRef(path) => {
                let message = format!("{symbol_str}: {name_string} is null");
                let validate_prefix = format!("{symbol_str}: {name_string}:");
                raw_params.push(RawParam {
                    decl: quote!(#name: *const #path),
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #name_string, ty: ::buckminster_core::ffi::meta::MetaRawType::ConstPtrMirror { crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME } }),
                    is_pointer: true,
                });
                // Validate before the reference exists: forming &T over an invalid enum discriminant is already UB.
                preludes.push(quote! {
                    if #name.is_null() {
                        return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, #message));
                    }
                    unsafe { <#path as ::buckminster_core::ffi::BuckminsterValidate>::buckminster_validate_raw(#name) }.map_err(|error| ::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!("{} {}", #validate_prefix, error)))?;
                    let #name = unsafe { &*#name };
                });
                assertions.push(shared::mirror_assertion(path));
                meta_params.push(quote!(::buckminster_core::ffi::meta::MetaParam { name: #name_string, default: #param_default, consumes: #param_consumes, bytes_of: #param_bytes_of, ty: ::buckminster_core::ffi::meta::MetaType::Mirror { crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME } }));
            }
            ParamKind::RefInOut(elem) => {
                let elem_ty = elem.rust_tokens();
                let elem_meta = elem.meta_tokens();
                let message = format!("{symbol_str}: {name_string} is null");
                let raw_meta = match elem {
                    Elem::Scalar(scalar) => {
                        let scalar = scalar.raw_meta_tokens();
                        quote!(::buckminster_core::ffi::meta::MetaRawType::MutPtrScalar { scalar: #scalar })
                    }
                    Elem::Mirror(path) => {
                        quote!(::buckminster_core::ffi::meta::MetaRawType::MutPtrMirror { crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME })
                    }
                    Elem::Rid(_) => unreachable!("&mut Rid is rejected at classification"),
                };
                raw_params.push(RawParam {
                    decl: quote!(#name: *mut #elem_ty),
                    meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #name_string, ty: #raw_meta }),
                    is_pointer: true,
                });
                // In-out means the caller promises a value on entry, so a mirror validates before &mut T forms.
                let validate = match elem.mirror_path() {
                    Some(path) => {
                        let validate_prefix = format!("{symbol_str}: {name_string}:");
                        quote! {
                            unsafe { <#path as ::buckminster_core::ffi::BuckminsterValidate>::buckminster_validate_raw(#name) }.map_err(|error| ::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!("{} {}", #validate_prefix, error)))?;
                        }
                    }
                    None => quote!(),
                };
                preludes.push(quote! {
                    if #name.is_null() {
                        return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, #message));
                    }
                    #validate
                    let #name = unsafe { &mut *#name };
                });
                if let Some(path) = elem.mirror_path() {
                    assertions.push(shared::mirror_assertion(path));
                }
                meta_params.push(quote!(::buckminster_core::ffi::meta::MetaParam { name: #name_string, default: #param_default, consumes: #param_consumes, bytes_of: #param_bytes_of, ty: ::buckminster_core::ffi::meta::MetaType::RefInOut { inner: &#elem_meta } }));
            }
        }
    }

    // Out-param tail and the call-and-write body. Out-params are non-null by caller contract; ptr::write avoids dropping whatever garbage the destination holds.
    let mut meta_returns: Vec<TokenStream> = Vec::new();
    let mut out_writes: Vec<TokenStream> = Vec::new();
    let mut tuple_locals: Vec<Ident> = Vec::new();
    for (index, (item, ret_name)) in returns.iter().zip(&ret_names).enumerate() {
        let ret_name_string = ret_name.to_string();
        let out_ident = format_ident!("out_{}", ret_name);
        let local = format_ident!("__value{}", index);
        tuple_locals.push(local.clone());
        let (out_ty, raw_meta, sem_meta, write_expr) = match item {
            RetItem::Scalar(scalar) => {
                let raw_ty = scalar.raw_tokens();
                let raw_scalar = scalar.raw_meta_tokens();
                let sem_scalar = scalar.meta_tokens();
                let write = if *scalar == Scalar::Bool {
                    quote!(#local as u8)
                } else {
                    quote!(#local)
                };
                (
                    raw_ty,
                    quote!(::buckminster_core::ffi::meta::MetaRawType::MutPtrScalar { scalar: #raw_scalar }),
                    quote!(::buckminster_core::ffi::meta::MetaType::Scalar { scalar: #sem_scalar }),
                    write,
                )
            }
            RetItem::Rid(marker) => (
                quote!(u64),
                quote!(::buckminster_core::ffi::meta::MetaRawType::MutPtrScalar {
                    scalar: ::buckminster_core::ffi::meta::MetaScalar::U64
                }),
                quote!(::buckminster_core::ffi::meta::MetaType::Rid { crate_name: <#marker as ::buckminster_core::ffi::meta::BuckminsterHandle>::CRATE, name: <#marker as ::buckminster_core::ffi::meta::BuckminsterHandle>::NAME }),
                quote!(#local.raw()),
            ),
            RetItem::Mirror(path) => {
                assertions.push(shared::mirror_assertion(path));
                (
                    quote!(#path),
                    quote!(::buckminster_core::ffi::meta::MetaRawType::MutPtrMirror { crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME }),
                    quote!(::buckminster_core::ffi::meta::MetaType::Mirror { crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE, name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME }),
                    quote!(#local),
                )
            }
        };
        let out_string = out_ident.to_string();
        raw_params.push(RawParam {
            decl: quote!(#out_ident: *mut #out_ty),
            meta: quote!(::buckminster_core::ffi::meta::MetaRawParam { name: #out_string, ty: #raw_meta }),
            is_pointer: true,
        });
        meta_returns.push(
            quote!(::buckminster_core::ffi::meta::MetaReturn { name: #ret_name_string, ty: #sem_meta }),
        );
        out_writes.push(quote! {
            unsafe { ::std::ptr::write(#out_ident, #write_expr) };
        });
    }

    // Plain bodies produce values directly; the rails can still report Panic or a marshaling error.
    let try_suffix = if fallible { quote!(?) } else { quote!() };
    let call = match returns.len() {
        0 => quote! {
            #fn_name(#(#call_args),*) #try_suffix;
        },
        1 => {
            let local = &tuple_locals[0];
            quote! {
                let #local = #fn_name(#(#call_args),*) #try_suffix;
            }
        }
        _ => quote! {
            let (#(#tuple_locals),*) = #fn_name(#(#call_args),*) #try_suffix;
        },
    };

    let has_pointers = raw_params.iter().any(|param| param.is_pointer);
    let raw_decls: Vec<&TokenStream> = raw_params.iter().map(|param| &param.decl).collect();
    let raw_metas: Vec<&TokenStream> = raw_params.iter().map(|param| &param.meta).collect();

    let wrapper_doc = format!(" FFI wrapper for `{name_str}`, generated by #[buckminster_export].");
    let header = if has_pointers {
        quote! {
            #[doc = #wrapper_doc]
            #[doc = ""]
            #[doc = " # Safety"]
            #[doc = " Out-params must be non-null and writable (the standard out-param contract); input pointers follow the span/struct contracts (null only for zero-length spans)."]
            #[unsafe(no_mangle)]
            // Spans and out-params widen the raw signature past the Rust one's arity, which clippy already judged at the source fn.
            #[allow(clippy::too_many_arguments)]
            pub unsafe extern "C" fn #symbol(#(#raw_decls),*) -> i32
        }
    } else {
        quote! {
            #[doc = #wrapper_doc]
            #[unsafe(no_mangle)]
            #[allow(clippy::too_many_arguments)]
            pub extern "C" fn #symbol(#(#raw_decls),*) -> i32
        }
    };

    let docs = shared::docs_tokens(&shared::doc_lines(&func.attrs));
    // An export's C# member is internal unless it names an audience.
    let audience = shared::audience_tokens(args.audience.as_deref(), None);
    let experimental = match &args.experimental {
        Some(feature) => quote!(::core::option::Option::Some(#feature)),
        None => quote!(::core::option::Option::None),
    };
    let placement = match (&args.on, &args.name) {
        (None, None) => quote!(::core::option::Option::None),
        (Some(root), Some(member)) => {
            // The root's identity is the demesne, which the export's leading parameter carries.
            let leads_with_rid = sig.inputs.first().is_some_and(|input| matches!(input, FnArg::Typed(typed) if shared::rid_marker(&typed.ty).is_some_and(|marker| marker.segments.last().is_some_and(|segment| segment.ident == "Demesne"))));
            if !leads_with_rid {
                return Err(syn::Error::new_spanned(
                    &sig.inputs,
                    "an export placed on a root leads with the demesne handle, the root's identity",
                ));
            }
            let (meta, check) = shared::root_placement_tokens(root, member, false);
            assertions.push(check);
            meta
        }
        _ => {
            return Err(syn::Error::new_spanned(
                &sig.ident,
                "`on = <Root>` and `name = <member>` go together",
            ));
        }
    };

    let metadata = quote! {
        #[cfg(feature = "ffi-dump")]
        ::buckminster_core::ffi::inventory::submit! {
            ::buckminster_core::ffi::meta::MetaExport {
                crate_name: ::core::env!("CARGO_PKG_NAME"),
                name: #name_str,
                symbol: #symbol_str,
                docs: #docs,
                audience: #audience,
                params: &[#(#meta_params),*],
                returns: &[#(#meta_returns),*],
                raw_params: &[#(#raw_metas),*],
                placement: #placement,
                experimental: #experimental,
            }
        }
    };

    Ok(quote! {
        #func

        #(#assertions)*

        #header {
            ::buckminster_core::ffi::guard(|| {
                #(#preludes)*
                #call
                #(#out_writes)*
                Ok(())
            })
        }

        #metadata
    })
}

/// `access = <accessor>[, scope = <CallScope>]` on a placed export: the author's fn takes the accessor's ctx first, and the export is a generated wrapper around it that owns the demesne lock (access check, scope, consumed-parameter removal), the same shape as an object member's.
fn expand_accessed(args: &shared::MacroArgs, mut func: ItemFn) -> syn::Result<TokenStream> {
    let (Some(on), Some(member)) = (&args.on, &args.name) else {
        return Err(syn::Error::new_spanned(
            &func.sig.ident,
            "`access` and `scope` describe a placed export's wrapper: add `on = <Root>, name = <member>`",
        ));
    };
    let Some(access) = &args.access else {
        return Err(syn::Error::new_spanned(
            &func.sig.ident,
            "`scope` wraps a generated wrapper's body, which `access = <accessor>` asks for",
        ));
    };
    let name = func.sig.ident.clone();
    let free_name = name.to_string();
    let mut params: Vec<(Ident, Type, Vec<syn::Attribute>)> = Vec::new();
    for input in &mut func.sig.inputs {
        let FnArg::Typed(typed) = input else {
            return Err(syn::Error::new_spanned(
                input,
                "a placed export takes no self",
            ));
        };
        let (annotations, kept): (Vec<syn::Attribute>, Vec<syn::Attribute>) = typed
            .attrs
            .drain(..)
            .partition(|attr| attr.path().is_ident("buckminster"));
        typed.attrs = kept;
        let syn::Pat::Ident(pat) = &*typed.pat else {
            return Err(syn::Error::new_spanned(
                &typed.pat,
                "placed export parameters must be plain identifiers",
            ));
        };
        params.push((pat.ident.clone(), (*typed.ty).clone(), annotations));
    }
    let Some(((_, _, ctx_attrs), extra)) = params.split_first() else {
        return Err(syn::Error::new_spanned(
            &func.sig,
            "an export with `access` takes the accessor's ctx as its first parameter",
        ));
    };
    if let Some(attr) = ctx_attrs.first() {
        return Err(syn::Error::new_spanned(
            attr,
            "the ctx parameter takes no #[buckminster(...)] annotations",
        ));
    }
    if let Some((ident, _, _)) = extra.iter().find(|(ident, _, _)| ident == "demesne") {
        return Err(syn::Error::new_spanned(
            ident,
            "parameters may not be named `demesne`: the wrapper's own parameter takes that name",
        ));
    }
    let returns = shared::classify_returns(&func.sig.output)?;
    let payload = match &func.sig.output {
        syn::ReturnType::Default => quote!(()),
        syn::ReturnType::Type(_, ty) if returns.fallible => {
            let Type::Path(path) = &**ty else {
                unreachable!("a fallible return is a Result path");
            };
            let segment = path
                .path
                .segments
                .last()
                .expect("a path has a last segment");
            let syn::PathArguments::AngleBracketed(arguments) = &segment.arguments else {
                unreachable!("Result carries its arguments");
            };
            let Some(syn::GenericArgument::Type(inner)) = arguments.args.first() else {
                unreachable!("Result's first argument is its payload type");
            };
            quote!(#inner)
        }
        syn::ReturnType::Type(_, ty) => quote!(#ty),
    };
    let consumed = crate::wrap::consumed_params(
        extra
            .iter()
            .map(|(ident, ty, attrs)| (ident, ty, &attrs[..])),
        &free_name,
        returns.fallible,
        &func.sig.output,
    )?;
    let extra_decls: Vec<TokenStream> = extra
        .iter()
        .map(|(ident, ty, attrs)| match &consumed {
            Some(consumed) if consumed.ident == *ident => consumed.export_decl(attrs),
            _ => quote!(#(#attrs)* #ident: #ty),
        })
        .collect();
    let extra_args: Vec<&Ident> = extra.iter().map(|(ident, _, _)| ident).collect();
    let alias = consumed.as_ref().map(crate::wrap::Consumed::alias_item);
    let removal = consumed
        .as_ref()
        .map(|consumed| consumed.removal(&free_name));
    let body_ident = format_ident!("__buckminster_body_{}", name);
    func.sig.ident = body_ident.clone();
    let docs: Vec<syn::Attribute> = func
        .attrs
        .iter()
        .filter(|attr| attr.path().is_ident("doc"))
        .cloned()
        .collect();
    func.attrs.retain(|attr| !attr.path().is_ident("doc"));
    let vis = std::mem::replace(&mut func.vis, syn::Visibility::Inherited);
    let call = quote!(#body_ident(__ctx #(, #extra_args)*));
    let dispatch = if returns.fallible {
        call
    } else {
        quote!(Ok(#call))
    };
    let no_state = format!(
        "{free_name}: demesne {{:#x}} has no state for this member's module (it was never initialized there)"
    );
    let body = crate::wrap::scoped(
        args.scope.as_ref(),
        &free_name,
        &payload,
        quote! {
            // The module state is checked before anything is consumed, so a refused call consumes nothing.
            if #access(demesne, __d).is_none() {
                return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!(#no_state, demesne.raw())));
            }
            #removal
            let ::core::option::Option::Some(__ctx) = #access(demesne, __d) else {
                return Err(::buckminster_core::ffi::FfiError::new(::buckminster_core::ffi::FfiCode::InvalidArgument, format!(#no_state, demesne.raw())));
            };
            #dispatch
        },
    );
    let wrapper = quote! {
        #(#docs)*
        #[allow(clippy::too_many_arguments)]
        #vis fn #name(
            demesne: ::buckminster_core::rid::Rid<::buckminster_core::handle::Demesne>,
            #(#extra_decls),*
        ) -> ::core::result::Result<#payload, ::buckminster_core::ffi::FfiError> {
            ::buckminster_core::demesne::with_demesne(demesne, |__d| {
                ::buckminster_core::ffi::object_access_check(__d, #free_name)?;
                #body
            })
        }
    };
    let audience = args.audience.as_ref().map(|name| quote!(audience = #name,));
    let ret_names = args
        .ret_names
        .as_ref()
        .map(|names| quote!(ret_names(#(#names),*),));
    let experimental = args
        .experimental
        .as_ref()
        .map(|feature| quote!(experimental = #feature,));
    let export = expand(
        quote!(#audience #ret_names #experimental on = #on, name = #member, member),
        wrapper,
    )?;
    Ok(quote! {
        #func

        #alias

        #export
    })
}

#[cfg(test)]
mod tests {
    use proc_macro2::TokenStream;
    use quote::quote;

    // The recorded raw metadata must describe the extern signature actually generated: the C# emitter consumes raw_params verbatim, so a disagreement becomes a silent ABI mismatch. Assertions match proc-macro2's token stringification, which the pinned toolchain keeps stable.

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

    // raw_params is the last MetaExport field, so splitting at its key separates semantic from raw metadata.
    fn split_semantic_raw(expansion: &str) -> (&str, &str) {
        let start = expansion
            .find("raw_params :")
            .expect("metadata block present");
        (&expansion[..start], &expansion[start..])
    }

    // `[]` is a slice parameter's default, recorded as Empty for every binding to apply as its own empty span.
    #[buckminster_test_support::test]
    fn empty_slice_default_is_recorded() {
        let expansion = expand_string(
            quote!(on = Queue, name = probe),
            quote! {
                fn probe(demesne: Rid<Demesne>, #[buckminster(default = [])] values: &[u32]) {
                    let _ = demesne;
                    let _ = values;
                }
            },
        );
        assert!(
            expansion.contains("MetaDefault :: Empty"),
            "the empty default is recorded: {expansion}"
        );
    }

    // A parameter named after a Rust keyword is written raw (`r#type`); the dump records the plain name, which is what every emitter spells.
    #[buckminster_test_support::test]
    fn raw_identifier_parameter_is_recorded_without_its_prefix() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(r#type: u32) -> u32 {
                    r#type
                }
            },
        );
        assert!(
            expansion.contains("\"type\""),
            "the plain name is recorded: {expansion}"
        );
        assert!(
            !expansion.contains("\"r#type\""),
            "the raw prefix never reaches the dump: {expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn bool_raw_layer_is_u8_in_decl_and_metadata() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(flag: bool) -> Result<bool, FfiError> {
                    Ok(flag)
                }
            },
        );
        assert!(
            expansion.contains("flag : u8"),
            "raw param decl: {expansion}"
        );
        assert!(
            expansion.contains("out_value : * mut u8"),
            "raw out decl: {expansion}"
        );
        let (semantic, raw) = split_semantic_raw(&expansion);
        assert!(
            !raw.contains("MetaScalar :: Bool"),
            "bool must never appear in raw metadata: {raw}"
        );
        assert!(
            raw.contains("MetaScalar :: U8"),
            "raw metadata records the u8 that actually crosses: {raw}"
        );
        assert!(
            semantic.contains("MetaScalar :: Bool"),
            "semantic metadata keeps bool for the wrapper layer: {semantic}"
        );
    }

    #[buckminster_test_support::test]
    fn str_raw_layer_is_ptr_len() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(text: &str) -> Result<(), FfiError> {
                    Ok(())
                }
            },
        );
        assert!(
            expansion.contains("text_ptr : * const u8 , text_len : usize"),
            "raw decls: {expansion}"
        );
        let (semantic, raw) = split_semantic_raw(&expansion);
        assert!(
            raw.contains(
                "ConstPtrScalar { scalar : :: buckminster_core :: ffi :: meta :: MetaScalar :: U8 }"
            ),
            "raw ptr metadata: {raw}"
        );
        assert!(
            raw.contains("MetaScalar :: USize"),
            "raw len metadata: {raw}"
        );
        assert!(
            semantic.contains("MetaType :: Str"),
            "semantic metadata: {semantic}"
        );
    }

    #[buckminster_test_support::test]
    fn scalar_slices_cross_as_ptr_and_len() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(values: &[u32]) -> Result<u64, FfiError> {
                    Ok(0)
                }
            },
        );
        assert!(
            expansion.contains("values_ptr : * const u32 , values_len : usize"),
            "raw decls: {expansion}"
        );
        let (semantic, raw) = split_semantic_raw(&expansion);
        assert!(
            raw.contains(
                "ConstPtrScalar { scalar : :: buckminster_core :: ffi :: meta :: MetaScalar :: U32 }"
            ),
            "raw ptr metadata: {raw}"
        );
        assert!(
            semantic.contains("MetaType :: SliceIn"),
            "semantic metadata: {semantic}"
        );
    }

    #[buckminster_test_support::test]
    fn mirror_slices_out_cross_as_mut_ptr_and_cap() {
        let expansion = expand_string(
            quote!(ret_names(written, remaining)),
            quote! {
                fn probe(buf: &mut [Pair]) -> Result<(u32, u32), FfiError> {
                    Ok((0, 0))
                }
            },
        );
        assert!(
            expansion.contains("buf_ptr : * mut Pair , buf_cap : usize"),
            "raw decls: {expansion}"
        );
        assert!(
            expansion.contains("out_written : * mut u32 , out_remaining : * mut u32"),
            "out-param tail order matches ret_names: {expansion}"
        );
        let (semantic, raw) = split_semantic_raw(&expansion);
        assert!(raw.contains("MutPtrMirror"), "raw ptr metadata: {raw}");
        assert!(
            semantic.contains("MetaType :: SliceOut"),
            "semantic metadata: {semantic}"
        );
        assert!(
            semantic.contains(r#"MetaReturn { name : "written""#),
            "return names recorded: {semantic}"
        );
    }

    #[buckminster_test_support::test]
    fn mirror_ref_crosses_as_const_ptr() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(pair: &Pair) -> Result<(), FfiError> {
                    Ok(())
                }
            },
        );
        assert!(
            expansion.contains("pair : * const Pair"),
            "raw decl: {expansion}"
        );
        let (semantic, raw) = split_semantic_raw(&expansion);
        assert!(raw.contains("ConstPtrMirror"), "raw metadata: {raw}");
        assert!(
            semantic.contains("MetaType :: Mirror"),
            "semantic metadata: {semantic}"
        );
    }

    #[buckminster_test_support::test]
    fn ref_in_out_crosses_as_mut_ptr() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(value: &mut u64) -> Result<(), FfiError> {
                    Ok(())
                }
            },
        );
        assert!(
            expansion.contains("value : * mut u64"),
            "raw decl: {expansion}"
        );
        let (semantic, raw) = split_semantic_raw(&expansion);
        assert!(
            raw.contains(
                "MutPtrScalar { scalar : :: buckminster_core :: ffi :: meta :: MetaScalar :: U64 }"
            ),
            "raw metadata: {raw}"
        );
        assert!(
            semantic.contains("MetaType :: RefInOut"),
            "semantic metadata: {semantic}"
        );
    }

    #[buckminster_test_support::test]
    fn struct_return_crosses_as_mut_ptr_out_param() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(a: u32) -> Result<Pair, FfiError> {
                    Ok(Pair { a, b: 0 })
                }
            },
        );
        assert!(
            expansion.contains("out_value : * mut Pair"),
            "raw out decl: {expansion}"
        );
        let (semantic, raw) = split_semantic_raw(&expansion);
        assert!(raw.contains("MutPtrMirror"), "raw metadata: {raw}");
        assert!(
            semantic.contains("MetaType :: Mirror"),
            "semantic metadata: {semantic}"
        );
    }

    #[buckminster_test_support::test]
    fn rid_crosses_as_u64_with_hidden_glue() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(engine: Rid<handle::Demesne>) -> Result<Rid<handle::Demesne>, FfiError> {
                    Ok(engine)
                }
            },
        );
        assert!(
            expansion.contains("engine : u64"),
            "raw param decl: {expansion}"
        );
        assert!(
            expansion.contains("out_value : * mut u64"),
            "raw out decl: {expansion}"
        );
        assert!(
            expansion.contains("Rid :: < handle :: Demesne > :: from_raw (engine)"),
            "param glue: {expansion}"
        );
        assert!(expansion.contains(". raw ()"), "return glue: {expansion}");
        let (semantic, raw) = split_semantic_raw(&expansion);
        assert!(
            raw.contains("MetaScalar :: U64"),
            "raw metadata is plain u64: {raw}"
        );
        assert!(
            !raw.contains("MetaType :: Rid"),
            "rid is a semantic kind, never a raw one: {raw}"
        );
        assert!(
            semantic.contains("MetaType :: Rid"),
            "semantic metadata: {semantic}"
        );
    }

    #[buckminster_test_support::test]
    fn bare_rid_is_rejected_by_name() {
        let error = expand_err(
            TokenStream::new(),
            quote! {
                fn probe(engine: Rid) -> Result<(), FfiError> {
                    let _ = engine;
                    Ok(())
                }
            },
        );
        assert!(
            error.contains("Rid<Marker>"),
            "bare Rid must be rejected by name rather than degrading into a trait-bound error: {error}"
        );
    }

    #[buckminster_test_support::test]
    fn plain_form_calls_the_body_without_the_error_channel() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(a: u32) -> u64 {
                    u64::from(a) * 2
                }
            },
        );
        assert!(
            expansion.contains("out_value : * mut u64"),
            "raw out decl: {expansion}"
        );
        assert!(
            expansion.contains("probe (a) ;"),
            "plain body call, no ?: {expansion}"
        );
        assert!(
            !expansion.contains("probe (a) ? ;"),
            "plain body call, no ?: {expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn enum_params_cross_as_repr_with_validated_glue() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(mode: LogLevel) -> Result<(), FfiError> {
                    let _ = mode;
                    Ok(())
                }
            },
        );
        assert!(
            expansion.contains(
                "mode : < LogLevel as :: buckminster_core :: ffi :: BuckminsterRepr > :: Repr"
            ),
            "raw decl is the repr projection: {expansion}"
        );
        assert!(
            expansion.contains("buckminster_from_raw (mode)"),
            "validated construction glue: {expansion}"
        );
        assert!(
            expansion.contains("\"buckminster_probe: mode:\""),
            "the glue prefixes where the value arrived: {expansion}"
        );
        let (semantic, raw) = split_semantic_raw(&expansion);
        assert!(
            raw.contains("EnumRepr"),
            "raw metadata records the enum identity: {raw}"
        );
        assert!(
            semantic.contains("MetaType :: Mirror"),
            "semantic metadata: {semantic}"
        );
    }

    fn assert_before(expansion: &str, first: &str, second: &str) {
        let a = expansion
            .find(first)
            .unwrap_or_else(|| panic!("missing {first:?} in {expansion}"));
        let b = expansion
            .find(second)
            .unwrap_or_else(|| panic!("missing {second:?} in {expansion}"));
        assert!(a < b, "{first:?} must precede {second:?}: {expansion}");
    }

    #[buckminster_test_support::test]
    fn mirror_ref_validates_raw_bytes_before_the_reference_forms() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(pair: &Pair) -> Result<(), FfiError> {
                    Ok(())
                }
            },
        );
        assert_before(&expansion, "buckminster_validate_raw (pair)", "& * pair");
        assert!(
            expansion.contains("\"buckminster_probe: pair:\""),
            "the field path is prefixed by the parameter: {expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn mirror_ref_in_out_validates_raw_bytes_before_the_reference_forms() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(pair: &mut Pair) -> Result<(), FfiError> {
                    Ok(())
                }
            },
        );
        assert_before(
            &expansion,
            "buckminster_validate_raw (pair)",
            "& mut * pair",
        );
    }

    #[buckminster_test_support::test]
    fn mirror_slice_in_validates_every_element_before_the_slice_forms() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(items: &[Pair]) -> Result<(), FfiError> {
                    Ok(())
                }
            },
        );
        assert_before(
            &expansion,
            "buckminster_validate_raw (items_ptr . add (index))",
            "from_raw_parts (items_ptr",
        );
    }

    #[buckminster_test_support::test]
    fn mirror_slice_out_and_scalar_shapes_do_not_validate() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(buf: &mut [Pair], values: &[u32], value: &mut u64) -> Result<(), FfiError> {
                    Ok(())
                }
            },
        );
        assert!(
            !expansion.contains("buckminster_validate_raw"),
            "{expansion}"
        );
    }

    #[buckminster_test_support::test]
    fn usize_param_stays_usize_at_the_raw_layer() {
        let expansion = expand_string(
            TokenStream::new(),
            quote! {
                fn probe(count: usize) -> Result<(), FfiError> {
                    Ok(())
                }
            },
        );
        assert!(expansion.contains("count : usize"), "raw decl: {expansion}");
        let (_, raw) = split_semantic_raw(&expansion);
        assert!(
            raw.contains(
                "Scalar { scalar : :: buckminster_core :: ffi :: meta :: MetaScalar :: USize }"
            ),
            "raw metadata: {raw}"
        );
    }
}
