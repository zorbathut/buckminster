//! Dump-only FFI metadata: #[buckminster_export]/#[buckminster_struct]/#[buckminster_enum] register these via inventory, and buckminster-ffi-dump serializes them for the C# generator. Never compiled into shipped artifacts -- this module exists only under the ffi-dump feature, which only the dump bin enables.
//!
//! The raw extern "C" signature is recorded here too (raw_params), authored by the macro at expansion time: the C# emitter consumes it verbatim instead of re-deriving it, so the expansion rules live in exactly one place and a rules mismatch between the Rust extern and the C# import cannot happen.

use serde::Serialize;

/// The scalar vocabulary. Bool never appears in a raw signature (it crosses as U8); it exists here so idiomatic params/returns can declare it and both wrappers translate.
#[derive(Serialize, Clone, Copy, PartialEq, Eq, Debug)]
#[serde(rename_all = "snake_case")]
pub enum MetaScalar {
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
    // snake_case would render this "u_size"; the JSON contract says "usize" like the Rust type it names.
    #[serde(rename = "usize")]
    USize,
    Bool,
}

/// A semantic (idiomatic-layer) type: what the Rust fn declares and what the C# wrapper exposes.
#[derive(Serialize, Clone, Copy, Debug)]
#[serde(rename_all = "snake_case", tag = "kind")]
pub enum MetaType {
    Scalar {
        scalar: MetaScalar,
    },
    /// `&str` in; crosses as (ptr, len).
    Str,
    /// `&[T]` in; crosses as (ptr, len).
    SliceIn {
        elem: &'static MetaType,
    },
    /// `&mut [T]` out-buffer (the poll shape); crosses as (ptr, cap).
    SliceOut {
        elem: &'static MetaType,
    },
    /// `&mut T` in-out; C# `ref`.
    RefInOut {
        inner: &'static MetaType,
    },
    /// A mirrored type, identified through the BuckminsterMirror trait (no token stringification). #[buckminster_enum] types implement BuckminsterMirror too, so the emitter resolves the name against BOTH the structs and enums sections and fails loudly on a miss -- the kind is deliberately not duplicated here.
    Mirror {
        crate_name: &'static str,
        name: &'static str,
    },
    /// A registry handle: `Rid<Marker>` in Rust, plain u64 at the raw layer. The marker's identity travels here so the emitter can name a typed C# handle -- a parameter name is not type identity, and guessing from one would be wrong the first time a name and its marker disagreed.
    Rid {
        crate_name: &'static str,
        name: &'static str,
    },
    /// An extern "C" fn pointer inside a #[buckminster_trait] vtable; C# sees IntPtr (the standing wasm binding constraint). Never appears in #[buckminster_struct] fields or export signatures.
    FnPtr,
}

/// A raw (extern "C" layer) parameter type: what the generated extern declares and what the C# [LibraryImport] declares.
#[derive(Serialize, Clone, Copy, Debug)]
#[serde(rename_all = "snake_case", tag = "kind")]
pub enum MetaRawType {
    Scalar {
        scalar: MetaScalar,
    },
    ConstPtrScalar {
        scalar: MetaScalar,
    },
    MutPtrScalar {
        scalar: MetaScalar,
    },
    ConstPtrMirror {
        crate_name: &'static str,
        name: &'static str,
    },
    MutPtrMirror {
        crate_name: &'static str,
        name: &'static str,
    },
    /// An enum crossing by value as its repr scalar; the emitter resolves the repr from the enums section.
    EnumRepr {
        crate_name: &'static str,
        name: &'static str,
    },
}

#[derive(Serialize, Debug)]
pub struct MetaParam {
    pub name: &'static str,
    pub ty: MetaType,
}

/// One value produced by an export: none = unit, one = return value, several = named tuple (names from #[buckminster_export(ret_names(...))]).
#[derive(Serialize, Debug)]
pub struct MetaReturn {
    pub name: &'static str,
    pub ty: MetaType,
}

#[derive(Serialize, Debug)]
pub struct MetaRawParam {
    pub name: &'static str,
    pub ty: MetaRawType,
}

#[derive(Serialize, Debug)]
pub struct MetaExport {
    pub crate_name: &'static str,
    pub name: &'static str,
    pub symbol: &'static str,
    pub docs: &'static [&'static str],
    pub public: bool,
    pub params: &'static [MetaParam],
    pub returns: &'static [MetaReturn],
    pub raw_params: &'static [MetaRawParam],
}

#[derive(Serialize, Debug)]
pub struct MetaField {
    pub name: &'static str,
    pub ty: MetaType,
    pub docs: &'static [&'static str],
}

#[derive(Serialize, Debug)]
pub struct MetaStruct {
    pub crate_name: &'static str,
    pub name: &'static str,
    pub docs: &'static [&'static str],
    pub public: bool,
    /// Some for #[buckminster_struct(event)] types: the EventTypeId the macro derived. Serialized as a hex string, not a JSON number -- ids exceed 2^53 and a double-parsing dump consumer would corrupt them silently.
    #[serde(serialize_with = "serialize_type_id")]
    pub type_id: Option<u64>,
    pub fields: &'static [MetaField],
}

fn serialize_type_id<S: serde::Serializer>(
    value: &Option<u64>,
    serializer: S,
) -> Result<S::Ok, S::Error> {
    match value {
        Some(id) => serializer.serialize_some(&format!("{id:#018x}")),
        None => serializer.serialize_none(),
    }
}

#[derive(Serialize, Debug)]
pub struct MetaVariant {
    pub name: &'static str,
    pub value: i64,
    pub docs: &'static [&'static str],
}

#[derive(Serialize, Debug)]
pub struct MetaEnum {
    pub crate_name: &'static str,
    pub name: &'static str,
    pub docs: &'static [&'static str],
    pub public: bool,
    pub repr: MetaScalar,
    /// A #[buckminster_enum(flags)] bit vocabulary: values crossing under this name are `Flags<E>` sets (any OR of the variants, including none), not single variants.
    pub flags: bool,
    pub variants: &'static [MetaVariant],
}

/// One method of a #[buckminster_trait] trait: the same param/return/raw model as an export, but the raw signature describes the vtable's fn pointer (userdata leads implicitly; the emitter prepends it).
#[derive(Serialize, Debug)]
pub struct MetaMethod {
    pub name: &'static str,
    pub docs: &'static [&'static str],
    pub params: &'static [MetaParam],
    pub returns: &'static [MetaReturn],
    pub raw_params: &'static [MetaRawParam],
}

/// A #[buckminster_trait] trait: C# implements the generated public interface, and the vtable (registered separately as a MetaStruct with FnPtr fields) carries it across.
#[derive(Serialize, Debug)]
pub struct MetaTrait {
    pub crate_name: &'static str,
    pub name: &'static str,
    pub docs: &'static [&'static str],
    pub public: bool,
    pub vtable: &'static str,
    pub methods: &'static [MetaMethod],
}

/// How one #[buckminster_object] method reaches C#: which export carries it, and which role it plays in the generated class shape.
#[derive(Serialize, Clone, Copy, PartialEq, Eq, Debug)]
#[serde(rename_all = "snake_case")]
pub enum MetaObjectKind {
    Create,
    Method,
    Consume,
    Destroy,
}

#[derive(Serialize, Debug)]
pub struct MetaObjectMethod {
    pub name: &'static str,
    pub kind: MetaObjectKind,
    /// Joins MetaExport.name within the same crate. `rust_only` creates have no export and are omitted from the list entirely.
    pub export: &'static str,
}

/// A #[buckminster_object] impl: the join table between an object's methods and their exports, plus the class-shape facts the C# emitter needs. The exports themselves are ordinary MetaExports -- this record adds only what the flat export list cannot say.
#[derive(Serialize, Debug)]
pub struct MetaObject {
    pub crate_name: &'static str,
    /// The handle marker's name (BuckminsterHandle::NAME) -- the object's identity is its handle type.
    pub name: &'static str,
    pub docs: &'static [&'static str],
    /// Some = emit a C# class of this name over the exports; None = the object stays Native.*-only.
    pub cs_class: Option<&'static str>,
    pub parent_crate: &'static str,
    pub parent_name: &'static str,
    /// Declaration order, which is also the generated class's member order.
    pub methods: &'static [MetaObjectMethod],
}

/// Type identity for mirrored types in export signatures: #[buckminster_struct]/#[buckminster_enum] implement this (dump builds only), and #[buckminster_export] metadata references the consts instead of stringifying tokens.
pub trait BuckminsterMirror {
    const CRATE: &'static str;
    const NAME: &'static str;
}

/// The same, for RID handle markers. Generated by `buckminster_handle_markers!` rather than derived by an attribute: there is nothing to derive from -- a marker is a bare ZST, so the impl IS the declaration.
pub trait BuckminsterHandle {
    const CRATE: &'static str;
    const NAME: &'static str;
}

inventory::collect!(MetaExport);
inventory::collect!(MetaStruct);
inventory::collect!(MetaEnum);
inventory::collect!(MetaTrait);
inventory::collect!(MetaObject);
