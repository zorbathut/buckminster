//! Pieces shared by the five attribute macros: the scalar vocabulary, type classification, attribute-arg parsing, and doc extraction.

use proc_macro2::TokenStream;
use quote::{format_ident, quote};
use syn::punctuated::Punctuated;
use syn::{Attribute, Expr, Ident, Lit, Meta, Token, Type, UnOp};

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Scalar {
    I8,
    U8,
    I16,
    U16,
    I32,
    U32,
    I64,
    U64,
    F32,
    F64,
    USize,
    Bool,
}

impl Scalar {
    pub fn from_type(ty: &Type) -> Option<Scalar> {
        let Type::Path(path) = ty else {
            return None;
        };
        let ident = path.path.get_ident()?;
        let scalar = match ident.to_string().as_str() {
            "i8" => Scalar::I8,
            "u8" => Scalar::U8,
            "i16" => Scalar::I16,
            "u16" => Scalar::U16,
            "i32" => Scalar::I32,
            "u32" => Scalar::U32,
            "i64" => Scalar::I64,
            "u64" => Scalar::U64,
            "f32" => Scalar::F32,
            "f64" => Scalar::F64,
            "usize" => Scalar::USize,
            "bool" => Scalar::Bool,
            _ => return None,
        };
        Some(scalar)
    }

    /// The Rust type this scalar occupies at the raw extern "C" layer. Bool crosses as u8, sidestepping .NET's 4-byte BOOL marshaling default.
    pub fn raw_tokens(self) -> TokenStream {
        match self {
            Scalar::I8 => quote!(i8),
            Scalar::U8 | Scalar::Bool => quote!(u8),
            Scalar::I16 => quote!(i16),
            Scalar::U16 => quote!(u16),
            Scalar::I32 => quote!(i32),
            Scalar::U32 => quote!(u32),
            Scalar::I64 => quote!(i64),
            Scalar::U64 => quote!(u64),
            Scalar::F32 => quote!(f32),
            Scalar::F64 => quote!(f64),
            Scalar::USize => quote!(usize),
        }
    }

    /// The `MetaScalar::X` expression for dump metadata.
    pub fn meta_tokens(self) -> TokenStream {
        let variant = match self {
            Scalar::I8 => "I8",
            Scalar::U8 => "U8",
            Scalar::I16 => "I16",
            Scalar::U16 => "U16",
            Scalar::I32 => "I32",
            Scalar::U32 => "U32",
            Scalar::I64 => "I64",
            Scalar::U64 => "U64",
            Scalar::F32 => "F32",
            Scalar::F64 => "F64",
            Scalar::USize => "USize",
            Scalar::Bool => "Bool",
        };
        let variant = format_ident!("{}", variant);
        quote!(::buckminster_core::ffi::meta::MetaScalar::#variant)
    }

    /// Like meta_tokens, but Bool records as U8: raw metadata must describe the extern signature that actually exists.
    pub fn raw_meta_tokens(self) -> TokenStream {
        if self == Scalar::Bool {
            Scalar::U8.meta_tokens()
        } else {
            self.meta_tokens()
        }
    }
}

/// A slice element or &mut inner: scalar or mirrored struct, or (in `&[T]` only) a Rid handle, which crosses as its u64 since Rid is repr(transparent).
#[derive(Clone)]
pub enum Elem {
    Scalar(Scalar),
    Mirror(syn::Path),
    Rid(syn::Path),
}

/// The marker path out of a `Rid<Marker>` handle type, recognized by token. An unrelated type named Rid fails the build, because the emitted glue names `::buckminster_core::rid::Rid` explicitly.
pub fn rid_marker(ty: &Type) -> Option<syn::Path> {
    let Type::Path(path) = ty else {
        return None;
    };
    let segment = path.path.segments.last()?;
    if segment.ident != "Rid" {
        return None;
    }
    let syn::PathArguments::AngleBracketed(args) = &segment.arguments else {
        return None;
    };
    if args.args.len() != 1 {
        return None;
    }
    match args.args.first()? {
        syn::GenericArgument::Type(Type::Path(marker)) => Some(marker.path.clone()),
        _ => None,
    }
}

/// True for anything spelled `Rid` that `rid_marker` could not read a marker out of (`Rid`, `Rid<A, B>`, `Rid<[u8; 4]>`). Every vocabulary branch checks this; otherwise such a type falls through to the mirrored-type arms and fails as trait-bound soup.
fn is_unreadable_rid(ty: &Type) -> bool {
    let Type::Path(path) = ty else {
        return false;
    };
    match path.path.segments.last() {
        Some(segment) => segment.ident == "Rid" && rid_marker(ty).is_none(),
        None => false,
    }
}

fn unreadable_rid_error(ty: &Type) -> syn::Error {
    syn::Error::new_spanned(
        ty,
        "a Rid must name exactly what it points at: write Rid<Marker> literally, with one marker type from some crate's `handle` module. A type alias for it does not work -- the macro reads the signature as written, and an alias hides the Rid entirely.",
    )
}

impl Elem {
    fn classify(ty: &Type) -> syn::Result<Elem> {
        if let Some(scalar) = Scalar::from_type(ty) {
            return Ok(Elem::Scalar(scalar));
        }
        if let Some(marker) = rid_marker(ty) {
            return Ok(Elem::Rid(marker));
        }
        if is_unreadable_rid(ty) {
            return Err(unreadable_rid_error(ty));
        }
        if let Type::Path(path) = ty {
            return Ok(Elem::Mirror(path.path.clone()));
        }
        Err(syn::Error::new_spanned(
            ty,
            "unsupported element type: expected a scalar or a #[buckminster_struct]-mirrored type",
        ))
    }

    pub fn rust_tokens(&self) -> TokenStream {
        match self {
            Elem::Scalar(Scalar::Bool) => unreachable!(
                "bool elements are rejected at classification (no element-wise conversion layer)"
            ),
            Elem::Scalar(scalar) => scalar.raw_tokens(),
            Elem::Mirror(path) => quote!(#path),
            Elem::Rid(marker) => quote!(::buckminster_core::rid::Rid<#marker>),
        }
    }

    pub fn meta_tokens(&self) -> TokenStream {
        match self {
            Elem::Scalar(scalar) => {
                let scalar = scalar.meta_tokens();
                quote!(::buckminster_core::ffi::meta::MetaType::Scalar { scalar: #scalar })
            }
            Elem::Mirror(path) => quote!(::buckminster_core::ffi::meta::MetaType::Mirror {
                crate_name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::CRATE,
                name: <#path as ::buckminster_core::ffi::meta::BuckminsterMirror>::NAME,
            }),
            Elem::Rid(marker) => quote!(::buckminster_core::ffi::meta::MetaType::Rid {
                crate_name: <#marker as ::buckminster_core::ffi::meta::BuckminsterHandle>::CRATE,
                name: <#marker as ::buckminster_core::ffi::meta::BuckminsterHandle>::NAME,
            }),
        }
    }

    pub fn mirror_path(&self) -> Option<&syn::Path> {
        match self {
            Elem::Scalar(_) | Elem::Rid(_) => None,
            Elem::Mirror(path) => Some(path),
        }
    }
}

/// The parameter vocabulary of #[buckminster_export] fns.
pub enum ParamKind {
    Scalar(Scalar),
    Rid(syn::Path),
    EnumVal(syn::Path),
    /// `Option<T>` for a scalar or enum T: a presence byte, then T's raw form.
    Option(OptionInner),
    /// A #[buckminster_descriptor], written `Name<'_>` (the lifetime argument is what marks it): one byte arena.
    Descriptor(Type),
    Str,
    SliceIn(Elem),
    SliceOut(Elem),
    MirrorRef(syn::Path),
    RefInOut(Elem),
}

/// The marker of a `Rid<Marker>` mirrored-struct field, None for any other field type. An unreadable Rid is an error here, since it would otherwise fall into the mirror arm and fail as trait-bound soup.
pub fn rid_field_marker(ty: &Type) -> syn::Result<Option<syn::Path>> {
    if let Some(marker) = rid_marker(ty) {
        return Ok(Some(marker));
    }
    if is_unreadable_rid(ty) {
        return Err(unreadable_rid_error(ty));
    }
    Ok(None)
}

/// What an `Option<T>` parameter wraps.
pub enum OptionInner {
    Scalar(Scalar),
    EnumVal(syn::Path),
}

/// The `T` of a type spelled `Option<T>`, recognized by token like Rid.
fn option_inner(ty: &Type) -> Option<&Type> {
    let Type::Path(path) = ty else {
        return None;
    };
    let segment = path.path.segments.last()?;
    if segment.ident != "Option" {
        return None;
    }
    let syn::PathArguments::AngleBracketed(args) = &segment.arguments else {
        return None;
    };
    match (args.args.len(), args.args.first()?) {
        (1, syn::GenericArgument::Type(inner)) => Some(inner),
        _ => None,
    }
}

pub fn classify_param(ty: &Type) -> syn::Result<ParamKind> {
    if let Some(inner) = option_inner(ty) {
        if let Some(scalar) = Scalar::from_type(inner) {
            return Ok(ParamKind::Option(OptionInner::Scalar(scalar)));
        }
        if rid_marker(inner).is_some() || is_unreadable_rid(inner) {
            return Err(syn::Error::new_spanned(
                ty,
                "Option<Rid> is outside the FFI vocabulary: the null handle already means absent",
            ));
        }
        if let Type::Path(path) = inner {
            return Ok(ParamKind::Option(OptionInner::EnumVal(path.path.clone())));
        }
        return Err(syn::Error::new_spanned(
            ty,
            "Option parameters wrap a scalar or an enum",
        ));
    }
    if let Some(scalar) = Scalar::from_type(ty) {
        // Bool slices and &mut bool are rejected below; a bare bool param is fine (crosses as u8).
        return Ok(ParamKind::Scalar(scalar));
    }
    if let Some(marker) = rid_marker(ty) {
        return Ok(ParamKind::Rid(marker));
    }
    if is_unreadable_rid(ty) {
        return Err(unreadable_rid_error(ty));
    }
    if let Type::Path(path) = ty
        && path.path.segments.last().is_some_and(|segment| matches!(&segment.arguments, syn::PathArguments::AngleBracketed(args) if args.args.iter().any(|arg| matches!(arg, syn::GenericArgument::Lifetime(_)))))
    {
        return Ok(ParamKind::Descriptor(ty.clone()));
    }
    match ty {
        // A bare non-scalar path can only be an enum-by-value, since structs pass by reference. Syntax can't tell them apart, so a bare struct (or a bare flags enum, which crosses only as Flags<E>) fails on the BuckminsterRepr bound, whose on_unimplemented message explains the fix.
        Type::Path(path) => Ok(ParamKind::EnumVal(path.path.clone())),
        Type::Reference(reference) => {
            let mutable = reference.mutability.is_some();
            match &*reference.elem {
                Type::Slice(slice) => {
                    let elem = Elem::classify(&slice.elem)?;
                    if let Elem::Scalar(Scalar::Bool) = elem {
                        return Err(syn::Error::new_spanned(
                            ty,
                            "bool slices are outside the FFI vocabulary (no element-wise conversion layer); use u8",
                        ));
                    }
                    if mutable {
                        if let Elem::Rid(_) = elem {
                            return Err(syn::Error::new_spanned(
                                ty,
                                "&mut [Rid] is outside the FFI vocabulary: handles go in by value or as &[Rid], and come back as return values",
                            ));
                        }
                        Ok(ParamKind::SliceOut(elem))
                    } else {
                        Ok(ParamKind::SliceIn(elem))
                    }
                }
                Type::Path(path) if path.path.is_ident("str") => {
                    if mutable {
                        return Err(syn::Error::new_spanned(
                            ty,
                            "&mut str is outside the FFI vocabulary; string output uses the &mut [u8] byte-buffer idiom",
                        ));
                    }
                    Ok(ParamKind::Str)
                }
                Type::Path(path) => {
                    if let Some(scalar) = Scalar::from_type(&reference.elem) {
                        if !mutable {
                            return Err(syn::Error::new_spanned(
                                ty,
                                "pass scalars by value, not by shared reference",
                            ));
                        }
                        if scalar == Scalar::Bool {
                            return Err(syn::Error::new_spanned(
                                ty,
                                "&mut bool has no consumer yet, so it is outside the FFI vocabulary until one lands; use &mut u8 or a return value",
                            ));
                        }
                        return Ok(ParamKind::RefInOut(Elem::Scalar(scalar)));
                    }
                    if rid_marker(&reference.elem).is_some() || is_unreadable_rid(&reference.elem) {
                        return Err(syn::Error::new_spanned(
                            ty,
                            "pass Rid by value, not by reference (it is a plain u64 handle)",
                        ));
                    }
                    if mutable {
                        Ok(ParamKind::RefInOut(Elem::Mirror(path.path.clone())))
                    } else {
                        Ok(ParamKind::MirrorRef(path.path.clone()))
                    }
                }
                _ => Err(syn::Error::new_spanned(
                    ty,
                    "unsupported reference parameter type: the FFI vocabulary is &str, &[T], &mut [T], &Struct, and &mut T (enums and scalars pass by value)",
                )),
            }
        }
        _ => Err(syn::Error::new_spanned(
            ty,
            "unsupported parameter type: the FFI vocabulary is scalars, Rid, enums, &str, &[T], &mut [T], &Struct, and &mut T",
        )),
    }
}

/// One value an export produces (a Result<T> payload, or one element of a tuple payload).
pub enum RetItem {
    Scalar(Scalar),
    Rid(syn::Path),
    Mirror(syn::Path),
}

impl RetItem {
    fn classify(ty: &Type) -> syn::Result<RetItem> {
        if let Some(scalar) = Scalar::from_type(ty) {
            return Ok(RetItem::Scalar(scalar));
        }
        if let Some(marker) = rid_marker(ty) {
            return Ok(RetItem::Rid(marker));
        }
        if is_unreadable_rid(ty) {
            return Err(unreadable_rid_error(ty));
        }
        if let Type::Path(path) = ty {
            return Ok(RetItem::Mirror(path.path.clone()));
        }
        Err(syn::Error::new_spanned(
            ty,
            "unsupported return type: Result payloads are (), scalars, Rid, mirrored structs and enums, or tuples of those",
        ))
    }
}

/// The classified return side of an export: what values come back, and whether the body has the FfiError channel (see buckminster_export for when it applies).
pub struct Returns {
    pub items: Vec<RetItem>,
    pub fallible: bool,
}

/// Splits the return type into 0 (unit), 1, or N (tuple) returned values, unwrapping `Result<T, FfiError>` when present.
pub fn classify_returns(output: &syn::ReturnType) -> syn::Result<Returns> {
    let syn::ReturnType::Type(_, ty) = output else {
        return Ok(Returns {
            items: Vec::new(),
            fallible: false,
        });
    };
    let (payload, fallible) = match result_payload(ty) {
        Some(payload) => (payload, true),
        None => (&**ty, false),
    };
    let items = match payload {
        Type::Tuple(tuple) if tuple.elems.is_empty() => Vec::new(),
        Type::Tuple(tuple) => tuple
            .elems
            .iter()
            .map(RetItem::classify)
            .collect::<syn::Result<Vec<RetItem>>>()?,
        other => vec![RetItem::classify(other)?],
    };
    Ok(Returns { items, fallible })
}

/// Some(T) when the type is `Result<T, ...>`, None for the plain (infallible) form.
fn result_payload(ty: &Type) -> Option<&Type> {
    let Type::Path(path) = ty else {
        return None;
    };
    let last = path
        .path
        .segments
        .last()
        .expect("a type path has at least one segment");
    if last.ident != "Result" {
        return None;
    }
    let syn::PathArguments::AngleBracketed(args) = &last.arguments else {
        return None;
    };
    let Some(syn::GenericArgument::Type(payload)) = args.args.first() else {
        return None;
    };
    Some(payload)
}

/// The parsed attribute arguments; each macro passes parse_args the set it accepts.
pub struct MacroArgs {
    // `audience = "game"`: the API audience the generated C# belongs to, by name (tools/lib/audiences.py, which ffigen checks it against); None leaves the item kind's default.
    pub audience: Option<String>,
    pub internal: bool,
    pub event: bool,
    // #[buckminster_struct(event, tail)]: the event's records carry a variable-length byte tail after the struct.
    pub tail: bool,
    // #[buckminster_struct(extended)]: bindings emit the struct as an immutable value type a hand-written half can add API to; `closed` also makes its constructor private.
    pub extended: bool,
    pub closed: bool,
    pub flags: bool,
    pub ret_names: Option<Vec<Ident>>,
    // #[buckminster_export(on = Root, name = member)]: the root the export surfaces on, and its member name.
    pub on: Option<syn::Path>,
    pub name: Option<Ident>,
    // #[buckminster_export(on = Root, ..., access = path[, scope = Type])]: the generated wrapper owns the demesne lock, and the body takes the accessor's ctx instead of the demesne handle.
    pub access: Option<syn::Path>,
    pub scope: Option<syn::Path>,
    // Set on generated wrappers routed through the export expansion (an object member's, or an access-owning placed export's): its parameter annotations have a reader, and it may consume.
    pub member: bool,
    // #[buckminster_export(on = Root, name = member, experimental = "Feature")]: the member belongs to one of its package's experimental features (ARCHITECTURE.md "Experimental features").
    pub experimental: Option<String>,
}

/// The audience of game-facing API, by its name in tools/lib/audiences.py's vocabulary.
pub const AUDIENCE_GAME: &str = "game";
/// The audience of a mirrored struct, enum or descriptor that doesn't name one, and of every generated plumbing type: binding-facing, in the crate's .Ffi namespace.
pub const AUDIENCE_TYPE_DEFAULT: &str = "binding";

/// The dump's `audience` for an item: `audience` as written, else the item kind's `default` (None: not API, C# internal).
pub fn audience_tokens(audience: Option<&str>, default: Option<&str>) -> TokenStream {
    match audience.or(default) {
        Some(name) => quote!(::core::option::Option::Some(#name)),
        None => quote!(::core::option::Option::None),
    }
}

/// The placement-metadata expression for a member on a root, checking at compile time that the path names a declared root.
pub fn root_placement_tokens(
    root: &syn::Path,
    member: &Ident,
    optional: bool,
) -> (TokenStream, TokenStream) {
    let member = member.to_string();
    let check = quote! {
        const _: fn() = || {
            fn __is_root<T: ::buckminster_core::ffi::BuckminsterRoot>() {}
            __is_root::<#root>();
        };
    };
    let meta = quote! {
        ::core::option::Option::Some(::buckminster_core::ffi::meta::MetaPlacement {
            member: #member,
            on_param: ::core::option::Option::None,
            on_root: ::core::option::Option::Some(::buckminster_core::ffi::meta::MetaRootRef {
                crate_name: <#root as ::buckminster_core::ffi::BuckminsterRoot>::CRATE,
                name: <#root as ::buckminster_core::ffi::BuckminsterRoot>::NAME,
            }),
            optional: #optional,
        })
    };
    (meta, check)
}

pub fn parse_args(attr: TokenStream, allowed: &[&str]) -> syn::Result<MacroArgs> {
    let mut args = MacroArgs {
        audience: None,
        internal: false,
        event: false,
        tail: false,
        extended: false,
        closed: false,
        flags: false,
        ret_names: None,
        on: None,
        name: None,
        access: None,
        scope: None,
        member: false,
        experimental: None,
    };
    if attr.is_empty() {
        return Ok(args);
    }
    let metas: Punctuated<Meta, Token![,]> =
        syn::parse::Parser::parse2(Punctuated::parse_terminated, attr)?;
    for meta in metas {
        match &meta {
            Meta::NameValue(pair)
                if allowed.contains(&"audience") && pair.path.is_ident("audience") =>
            {
                let syn::Expr::Lit(syn::ExprLit {
                    lit: syn::Lit::Str(value),
                    ..
                }) = &pair.value
                else {
                    return Err(syn::Error::new_spanned(
                        &pair.value,
                        "`audience` names an API audience as a string, like \"game\" or \"binding\"",
                    ));
                };
                let audience = value.value();
                if audience.is_empty() || !audience.chars().all(|c| c.is_ascii_lowercase()) {
                    return Err(syn::Error::new_spanned(
                        &pair.value,
                        "an API audience's name is a lowercase word, like \"game\" or \"binding\" (tools/lib/audiences.py)",
                    ));
                }
                args.audience = Some(audience);
            }
            Meta::Path(path) if allowed.contains(&"internal") && path.is_ident("internal") => {
                args.internal = true;
            }
            Meta::Path(path) if allowed.contains(&"event") && path.is_ident("event") => {
                args.event = true;
            }
            Meta::Path(path) if allowed.contains(&"tail") && path.is_ident("tail") => {
                args.tail = true;
            }
            Meta::Path(path) if allowed.contains(&"extended") && path.is_ident("extended") => {
                args.extended = true;
            }
            Meta::Path(path) if allowed.contains(&"closed") && path.is_ident("closed") => {
                args.closed = true;
            }
            Meta::Path(path) if allowed.contains(&"flags") && path.is_ident("flags") => {
                args.flags = true;
            }
            Meta::Path(path) if allowed.contains(&"member") && path.is_ident("member") => {
                args.member = true;
            }
            Meta::NameValue(pair) if allowed.contains(&"on") && pair.path.is_ident("on") => {
                let syn::Expr::Path(value) = &pair.value else {
                    return Err(syn::Error::new_spanned(
                        &pair.value,
                        "`on` names a root by path",
                    ));
                };
                args.on = Some(value.path.clone());
            }
            Meta::NameValue(pair) if allowed.contains(&"on") && pair.path.is_ident("name") => {
                let syn::Expr::Path(value) = &pair.value else {
                    return Err(syn::Error::new_spanned(
                        &pair.value,
                        "`name` is a snake_case member name",
                    ));
                };
                args.name = Some(value.path.require_ident()?.clone());
            }
            Meta::NameValue(pair)
                if allowed.contains(&"access")
                    && (pair.path.is_ident("access") || pair.path.is_ident("scope")) =>
            {
                let syn::Expr::Path(value) = &pair.value else {
                    return Err(syn::Error::new_spanned(
                        &pair.value,
                        "`access` names an accessor fn and `scope` a CallScope type, by path",
                    ));
                };
                if pair.path.is_ident("access") {
                    args.access = Some(value.path.clone());
                } else {
                    args.scope = Some(value.path.clone());
                }
            }
            Meta::NameValue(pair)
                if allowed.contains(&"experimental") && pair.path.is_ident("experimental") =>
            {
                let syn::Expr::Lit(syn::ExprLit {
                    lit: syn::Lit::Str(value),
                    ..
                }) = &pair.value
                else {
                    return Err(syn::Error::new_spanned(
                        &pair.value,
                        "`experimental` names one of the package's features as a string, like \"TimestampQueries\"",
                    ));
                };
                let feature = value.value();
                let mut chars = feature.chars();
                if !chars.next().is_some_and(|first| first.is_ascii_uppercase())
                    || !chars.all(|rest| rest.is_ascii_alphanumeric())
                {
                    return Err(syn::Error::new_spanned(
                        &pair.value,
                        "an experimental feature's name is PascalCase, like \"TimestampQueries\", as its package.xml declares it",
                    ));
                }
                args.experimental = Some(feature);
            }
            Meta::List(list)
                if allowed.contains(&"ret_names") && list.path.is_ident("ret_names") =>
            {
                let names: Punctuated<Ident, Token![,]> =
                    list.parse_args_with(Punctuated::parse_terminated)?;
                args.ret_names = Some(names.into_iter().collect());
            }
            _ => {
                // `member` is the object macro's internal marker, not an author-facing argument.
                let expected = allowed
                    .iter()
                    .filter(|name| **name != "member")
                    .map(|name| match *name {
                        "ret_names" => "`ret_names(...)`".to_string(),
                        "on" => "`on = <Root>, name = <member>`".to_string(),
                        "access" => "`access = <accessor>`, `scope = <CallScope type>`".to_string(),
                        "experimental" => "`experimental = \"<Feature>\"`".to_string(),
                        "audience" => "`audience = \"<audience>\"`".to_string(),
                        other => format!("`{other}`"),
                    })
                    .collect::<Vec<_>>()
                    .join(" or ");
                return Err(syn::Error::new_spanned(
                    meta,
                    format!("unsupported argument: expected {expected}"),
                ));
            }
        }
    }
    Ok(args)
}

/// A name as the dump records it: a raw identifier (`r#type`, for a WebGPU field named after a Rust keyword) without its `r#`, so emitters see the plain name. Every field, parameter, variant and trait-method name goes through this; function and method names don't need to, since a raw one fails expansion when the macro splices it into a symbol name.
pub fn ident_name(ident: &Ident) -> String {
    syn::ext::IdentExt::unraw(ident).to_string()
}

/// render_surface -> RenderSurface: the derived C# class name for #[buckminster_object(cs_class)]. Keep in step with _pascal in tools/lib/ffigen.py.
pub fn snake_to_pascal(name: &str) -> String {
    name.split('_')
        .map(|part| {
            let mut chars = part.chars();
            match chars.next() {
                Some(first) => first.to_ascii_uppercase().to_string() + chars.as_str(),
                None => String::new(),
            }
        })
        .collect()
}

/// EngineConfig -> engine_config, for the buckminster_layout_* symbols and #[buckminster_object]'s handle-parameter names. Keep in step with _snake in tools/lib/ffigen.py; divergence surfaces only as EntryPointNotFound in the generated layout test.
pub fn pascal_to_snake(name: &str) -> String {
    let mut snake = String::new();
    for (index, character) in name.chars().enumerate() {
        if character.is_uppercase() && index != 0 {
            snake.push('_');
        }
        snake.push(character.to_ascii_lowercase());
    }
    snake
}

/// Doc lines from `///` comments, one leading space trimmed, for dump metadata.
pub fn doc_lines(attrs: &[Attribute]) -> Vec<String> {
    let mut lines = Vec::new();
    for attr in attrs {
        if let Meta::NameValue(pair) = &attr.meta
            && pair.path.is_ident("doc")
            && let Expr::Lit(lit) = &pair.value
            && let Lit::Str(text) = &lit.lit
        {
            let text = text.value();
            lines.push(text.strip_prefix(' ').unwrap_or(&text).to_string());
        }
    }
    lines
}

/// True when the item carries `#[repr(...)]` containing exactly the given ident (e.g. "C", "i32").
pub fn has_repr(attrs: &[Attribute], wanted: &str) -> bool {
    for attr in attrs {
        if !attr.path().is_ident("repr") {
            continue;
        }
        let Ok(metas) = attr.parse_args_with(Punctuated::<Meta, Token![,]>::parse_terminated)
        else {
            continue;
        };
        for meta in metas {
            if let Meta::Path(path) = meta
                && path.is_ident(wanted)
            {
                return true;
            }
        }
    }
    false
}

/// Enum discriminant expression (integer literal, optionally negated) -> i64. Expr::Group unwraps the invisible delimiters of a macro_rules `$value:literal`.
pub fn discriminant_value(expr: &Expr) -> syn::Result<i64> {
    match expr {
        Expr::Group(group) => discriminant_value(&group.expr),
        Expr::Paren(paren) => discriminant_value(&paren.expr),
        Expr::Lit(lit) => {
            if let Lit::Int(value) = &lit.lit {
                return value.base10_parse::<i64>();
            }
            Err(syn::Error::new_spanned(
                expr,
                "enum discriminants must be integer literals",
            ))
        }
        Expr::Unary(unary) => {
            if let UnOp::Neg(_) = unary.op {
                return Ok(-discriminant_value(&unary.expr)?);
            }
            Err(syn::Error::new_spanned(
                expr,
                "enum discriminants must be integer literals",
            ))
        }
        _ => Err(syn::Error::new_spanned(
            expr,
            "enum discriminants must be explicit integer literals",
        )),
    }
}

/// The always-on BuckminsterMirrored assertion for a mirrored type mentioned in a signature: unmarked types fail every build, not just dump builds.
pub fn mirror_assertion(path: &syn::Path) -> TokenStream {
    quote! {
        const _: () = {
            const fn assert_mirrored<T: ::buckminster_core::ffi::BuckminsterMirrored>() {}
            assert_mirrored::<#path>();
        };
    }
}

/// `&["line", "line"]` metadata tokens for doc lines.
pub fn docs_tokens(lines: &[String]) -> TokenStream {
    quote!(&[#(#lines),*])
}

/// A parameter's `#[buckminster(...)]` annotations: an authored default (a literal, an enum variant, or `[]` for a slice), whether a successful call consumes the objects passed, and whether a byte slice is a view of any plain data (`bytes_of`).
pub struct ParamAttrs {
    pub default: Option<Expr>,
    pub consumes: bool,
    pub bytes_of: bool,
}

/// Removes and parses the `#[buckminster(...)]` attributes on one parameter. Rust rejects unknown attributes on parameters, so every macro that sees a parameter strips them before re-emitting it.
pub fn take_param_attrs(attrs: &mut Vec<Attribute>) -> syn::Result<ParamAttrs> {
    let mut parsed = ParamAttrs {
        default: None,
        consumes: false,
        bytes_of: false,
    };
    let mut kept = Vec::new();
    for attr in attrs.drain(..) {
        if !attr.path().is_ident("buckminster") {
            kept.push(attr);
            continue;
        }
        let metas: Punctuated<Meta, Token![,]> =
            attr.parse_args_with(Punctuated::parse_terminated)?;
        for meta in metas {
            match &meta {
                Meta::Path(path) if path.is_ident("consumes") => parsed.consumes = true,
                Meta::Path(path) if path.is_ident("bytes_of") => parsed.bytes_of = true,
                Meta::NameValue(pair) if pair.path.is_ident("default") => {
                    parsed.default = Some(pair.value.clone());
                }
                _ => {
                    return Err(syn::Error::new_spanned(
                        meta,
                        "unsupported parameter annotation: expected `default = <literal, enum variant, or [] for a slice>`, `consumes` or `bytes_of`",
                    ));
                }
            }
        }
    }
    *attrs = kept;
    Ok(parsed)
}

/// The `MetaDefault` expression for an authored default, plus a const item that type-checks it against the parameter's type (so `default = 1.5` on a u32 fails the build, and a variant must exist).
pub fn default_tokens(value: &Expr, ty: &Type) -> syn::Result<(TokenStream, TokenStream)> {
    let (literal, negative) = match value {
        Expr::Lit(lit) => (Some(&lit.lit), false),
        Expr::Unary(unary) if matches!(unary.op, UnOp::Neg(_)) => match &*unary.expr {
            Expr::Lit(lit) => (Some(&lit.lit), true),
            _ => (None, false),
        },
        _ => (None, false),
    };
    let sign = if negative { "-" } else { "" };
    if let Some(literal) = literal {
        let meta = match literal {
            Lit::Int(int) => {
                let text = format!("{sign}{}", int.base10_digits());
                quote!(::buckminster_core::ffi::meta::MetaDefault::Integer { value: #text })
            }
            Lit::Float(float) => {
                let text = format!("{sign}{}", float.base10_digits());
                quote!(::buckminster_core::ffi::meta::MetaDefault::Float { value: #text })
            }
            Lit::Bool(flag) if !negative => {
                let flag = flag.value;
                quote!(::buckminster_core::ffi::meta::MetaDefault::Bool { value: #flag })
            }
            _ => {
                return Err(syn::Error::new_spanned(
                    value,
                    "a default is an integer, float or bool literal, or an enum variant name",
                ));
            }
        };
        return Ok((meta, quote!(const _: #ty = #value;)));
    }
    if let Expr::Path(path) = value
        && let Some(variant) = path.path.get_ident()
    {
        let name = variant.to_string();
        return Ok((
            quote!(::buckminster_core::ffi::meta::MetaDefault::Variant { name: #name }),
            quote!(const _: #ty = <#ty>::#variant;),
        ));
    }
    Err(syn::Error::new_spanned(
        value,
        "a default is an integer, float or bool literal, or an enum variant name",
    ))
}
