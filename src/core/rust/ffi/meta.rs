//! Dump-only FFI metadata: the binding macros register these via inventory, and buckminster-ffi-dump serializes them for the C# generator. Exists only under the ffi-dump feature, never in shipped artifacts.
//!
//! The macro also records the raw extern "C" signature (raw_params), which the C# emitter consumes verbatim, so the expansion rules live in one place and the Rust extern and C# import cannot disagree.

use serde::Serialize;

/// The scalar vocabulary. Bool crosses as U8 and never appears in a raw signature; it exists for idiomatic params and returns and mirrored-struct fields.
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
    /// A mirrored type, identified through the BuckminsterMirror trait (no token stringification). Enums implement it too, so the emitter resolves the name against both the structs and enums sections and fails loudly on a miss; the kind is deliberately not duplicated here.
    Mirror {
        crate_name: &'static str,
        name: &'static str,
    },
    /// A registry handle: `Rid<Marker>` in Rust, plain u64 at the raw layer. Carries the marker's identity so the emitter can name a typed C# handle without guessing from parameter names.
    Rid {
        crate_name: &'static str,
        name: &'static str,
    },
    /// An extern "C" fn pointer inside a #[buckminster_trait] vtable; C# sees IntPtr (a wasm binding constraint). Never appears in #[buckminster_struct] fields or export signatures.
    FnPtr,
    /// `Option<T>`: as a parameter, for a scalar or enum T, a presence byte (0 or 1) followed by T's raw form; as a descriptor field, for any field kind, an arena offset (0 = absent).
    Option {
        inner: &'static MetaType,
    },
    /// A `#[buckminster_descriptor]` parameter, crossing as one byte arena (ptr, len) with its root node at offset 0.
    Descriptor {
        crate_name: &'static str,
        name: &'static str,
    },
    /// A descriptor's list field (`DescList<T>`): an arena span of T's wire nodes.
    List {
        elem: &'static MetaType,
    },
}

/// A parameter's authored default, which every language binding applies as its own default argument. Integers and floats are carried as their Rust literal text, since JSON doubles would corrupt a u64 above 2^53.
#[derive(Serialize, Clone, Copy, Debug)]
#[serde(rename_all = "snake_case", tag = "kind")]
pub enum MetaDefault {
    Integer {
        value: &'static str,
    },
    Float {
        value: &'static str,
    },
    Bool {
        value: bool,
    },
    /// A variant of the parameter's enum type, by name.
    Variant {
        name: &'static str,
    },
    /// An empty slice, written `[]`: the one default a slice parameter takes.
    Empty,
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
    /// From `#[buckminster(default = ...)]`; None means the parameter is mandatory (an Option parameter is implicitly absent when omitted, which needs no default).
    pub default: Option<MetaDefault>,
    /// From `#[buckminster(consumes)]` on a Rid or Rid-slice parameter: a successful call removes the objects passed, so every binding retires its wrappers for them afterwards (and only after success).
    pub consumes: bool,
    /// From `#[buckminster(bytes_of)]` on a `&[u8]` input: the bytes are a view of any plain data, so a binding may take a span of any unmanaged element type and pass its bytes.
    pub bytes_of: bool,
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
    /// The API audience the generated C# belongs to, by name (tools/lib/audiences.py, plus "game" for the default); None for an item kept out of the API, C# internal.
    pub audience: Option<&'static str>,
    pub params: &'static [MetaParam],
    pub returns: &'static [MetaReturn],
    pub raw_params: &'static [MetaRawParam],
    /// From `#[buckminster_export(on = Root, name = member)]`: the export surfaces as a member of that root (its leading demesne parameter is the root's identity).
    pub placement: Option<MetaPlacement>,
    /// From `#[buckminster_export(..., experimental = "Feature")]`: the experimental feature of the crate's package the generated member belongs to (ARCHITECTURE.md "Experimental features").
    pub experimental: Option<&'static str>,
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
    /// The API audience the generated C# belongs to, by name (tools/lib/audiences.py, plus "game" for the default); None for an item kept out of the API, C# internal.
    pub audience: Option<&'static str>,
    /// #[buckminster_struct(extended)]: bindings emit the struct as an immutable value type (read-only fields, a component constructor) that a hand-written half may add API to.
    pub extended: bool,
    /// #[buckminster_struct(extended, closed)]: the component constructor is private too, so only hand-written API builds one.
    pub closed: bool,
    /// Some for #[buckminster_struct(event)] types. Serialized as a hex string because ids exceed 2^53 and a double-parsing consumer would silently corrupt them.
    #[serde(serialize_with = "serialize_type_id")]
    pub type_id: Option<u64>,
    /// #[buckminster_struct(event, tail)]: the event's records carry a variable-length byte tail after the struct.
    pub tail: bool,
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

/// One descriptor field. Named types (enums, flag sets, mirrored structs, nested descriptors) appear as Mirror, resolved by the emitter against all three sections. The wire node's layout derives from the field order and kinds, by the rules in ffi/desc.rs, and its generated layout seam pins that.
#[derive(Serialize, Debug)]
pub struct MetaDescField {
    pub name: &'static str,
    pub ty: MetaType,
    pub docs: &'static [&'static str],
    /// From `#[buckminster(default = ...)]` on a scalar or enum field. Lists default to empty and options to absent without one.
    pub default: Option<MetaDefault>,
}

/// A `#[buckminster_descriptor]` type: an in-only tree of fields, crossing the FFI as one arena. Bindings emit it as a class (required members, authored defaults) plus an internal wire node and encoder.
#[derive(Serialize, Debug)]
pub struct MetaDescriptor {
    pub crate_name: &'static str,
    pub name: &'static str,
    pub docs: &'static [&'static str],
    /// The API audience the generated C# belongs to, by name (tools/lib/audiences.py, plus "game" for the default); None for an item kept out of the API, C# internal.
    pub audience: Option<&'static str>,
    pub fields: &'static [MetaDescField],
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
    /// The API audience the generated C# belongs to, by name (tools/lib/audiences.py, plus "game" for the default); None for an item kept out of the API, C# internal.
    pub audience: Option<&'static str>,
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
    /// The API audience the generated C# belongs to, by name (tools/lib/audiences.py, plus "game" for the default); None for an item kept out of the API, C# internal.
    pub audience: Option<&'static str>,
    pub vtable: &'static str,
    pub methods: &'static [MetaMethod],
}

/// How one #[buckminster_object] method reaches C#: which export carries it, and which role it plays in the generated class shape.
#[derive(Serialize, Clone, Copy, PartialEq, Eq, Debug)]
#[serde(rename_all = "snake_case")]
pub enum MetaObjectKind {
    Create,
    Method,
    /// A no-argument method returning a scalar or enum value, which bindings may surface as a property.
    Getter,
    Consume,
    Destroy,
}

#[derive(Serialize, Debug)]
pub struct MetaObjectMethod {
    pub name: &'static str,
    pub kind: MetaObjectKind,
    /// Joins MetaExport.name within the same crate. `rust_only` creates have no export and are omitted from the list entirely.
    pub export: &'static str,
    /// From `#[object(internal)]`: the method stays in the binding's plumbing layer and is never a member of the object's class.
    pub internal: bool,
    /// Creates only: where a binding surfaces this create as a member, if anywhere. None leaves it in the plumbing layer.
    pub placement: Option<MetaPlacement>,
}

/// Where a create or export appears in the bindings: as `member` on the class of the parameter named `on_param` (`encoder.begin_render_pass(...)`), or on the root `on_root` (`device.create_buffer(...)`). The member name is language-neutral snake_case; each binding cases it.
#[derive(Serialize, Debug)]
pub struct MetaPlacement {
    pub member: &'static str,
    pub on_param: Option<&'static str>,
    pub on_root: Option<MetaRootRef>,
    /// Creates only: the create may produce no object (a domain outcome, such as a skipped frame), so bindings return a nullable result. Otherwise a create always produces one.
    pub optional: bool,
}

#[derive(Serialize, Debug)]
pub struct MetaRootRef {
    pub crate_name: &'static str,
    pub name: &'static str,
}

/// A root: a class whose identity is the demesne itself, with no registry of its own (WebGPU's device and queue). Declared by `buckminster_roots!`; creates and exports placed on it become its members, and `children` are further roots it hands out as members.
#[derive(Serialize, Debug)]
pub struct MetaRoot {
    pub crate_name: &'static str,
    pub name: &'static str,
    pub docs: &'static [&'static str],
    /// The API audience the generated C# belongs to, by name (tools/lib/audiences.py, plus "game" for the default); None for an item kept out of the API, C# internal.
    pub audience: Option<&'static str>,
    pub children: &'static [MetaRootChild],
}

#[derive(Serialize, Debug)]
pub struct MetaRootChild {
    /// The member name, snake_case.
    pub member: &'static str,
    /// The child root's name, in the same crate.
    pub root: &'static str,
}

/// A #[buckminster_object] impl: the join table between an object's methods and their exports (ordinary MetaExports), plus the class-shape facts the C# emitter needs.
#[derive(Serialize, Debug)]
pub struct MetaObject {
    pub crate_name: &'static str,
    /// The handle marker's name (BuckminsterHandle::NAME) -- the object's identity is its handle type.
    pub name: &'static str,
    pub docs: &'static [&'static str],
    /// Some = emit a C# class of this name over the exports; None = the object stays Native.*-only.
    pub cs_class: Option<&'static str>,
    /// "game" for a `cs_class` class; None for `cs_class(internal)`, a class for plumbing or probes in no public API, or for no class at all.
    pub audience: Option<&'static str>,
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

/// The same, for RID handle markers. Generated by `buckminster_handle_markers!` rather than an attribute: a marker is a bare ZST, so there is nothing to derive from.
pub trait BuckminsterHandle {
    const CRATE: &'static str;
    const NAME: &'static str;
}

inventory::collect!(MetaExport);
inventory::collect!(MetaStruct);
inventory::collect!(MetaEnum);
inventory::collect!(MetaTrait);
inventory::collect!(MetaObject);
inventory::collect!(MetaRoot);
inventory::collect!(MetaDescriptor);
