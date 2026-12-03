//! Descriptor decoding: the runtime half of `#[buckminster_descriptor]`. A descriptor crosses the FFI as one byte arena (ARCHITECTURE.md, FFI): the root node at offset 0, every string and list a `WireSpan` of offsets into the same arena, every optional field an offset (0 = absent, since nothing but the root lives at 0). Nodes are read unaligned and every wire field type accepts any bit pattern, so decoding never chases a caller-chosen pointer and needs no alignment: each offset is bounds-checked, and each value validated, with the field path in the error.

use std::mem::{MaybeUninit, size_of};

use crate::ffi::{BuckminsterFlags, BuckminsterRepr, BuckminsterValidate, Flags};
use crate::rid::Rid;

/// A string or list on the wire: a byte offset into the arena and a length (bytes for a string, elements for a list).
#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct WireSpan {
    pub offset: u32,
    pub len: u32,
}

/// One descriptor field kind: its wire form and its validating decode. Every type a descriptor field may hold implements it: scalars, `Rid`s, `&str`, `DescList`, `Option`, and (through their macros) mirrored enums, `Flags` sets, `Copy` mirrored structs and descriptors.
///
/// # Safety
///
/// `Wire` must be valid for every bit pattern (the arena holds whatever the caller wrote), and `decode` must accept or refuse every value without undefined behavior.
#[diagnostic::on_unimplemented(
    message = "`{Self}` cannot be a descriptor field",
    note = "descriptor fields are scalars, Rid, &str, DescList, Option, #[buckminster_enum] types, Flags sets, #[buckminster_descriptor] types, and #[buckminster_struct] types that derive Copy"
)]
pub unsafe trait DescField<'a>: Sized + Copy {
    type Wire: Copy;
    /// Decodes and validates one value; Err names what is wrong, and the caller prefixes the field path.
    fn decode(wire: Self::Wire, arena: &'a [u8]) -> Result<Self, String>;
}

/// Reads a `T` at `offset`, refusing one that runs past the arena.
fn read_at<T: Copy>(arena: &[u8], offset: usize) -> Result<T, String> {
    let end = offset
        .checked_add(size_of::<T>())
        .ok_or_else(|| format!("offset {offset} overflows"))?;
    if end > arena.len() {
        return Err(format!(
            "a {}-byte node at offset {offset} runs past the {}-byte arena",
            size_of::<T>(),
            arena.len()
        ));
    }
    // SAFETY: the range is in bounds, and every Wire type accepts any bit pattern (the DescField contract); read_unaligned needs no alignment.
    Ok(unsafe { std::ptr::read_unaligned(arena.as_ptr().add(offset).cast::<T>()) })
}

/// Decodes the descriptor whose root node sits at offset 0 of `arena`.
pub fn decode_root<'a, T: DescField<'a>>(arena: &'a [u8]) -> Result<T, String> {
    T::decode(read_at::<T::Wire>(arena, 0)?, arena)
}

macro_rules! scalar_fields {
    ($($ty:ty),*) => {$(
        unsafe impl<'a> DescField<'a> for $ty {
            type Wire = $ty;
            fn decode(wire: $ty, _arena: &'a [u8]) -> Result<$ty, String> {
                Ok(wire)
            }
        }
    )*};
}
scalar_fields!(i8, u8, i16, u16, i32, u32, i64, u64, f32, f64);

// Through u8: a bool holding 2 is already undefined behavior, so the wire carries the byte.
unsafe impl<'a> DescField<'a> for bool {
    type Wire = u8;
    fn decode(wire: u8, _arena: &'a [u8]) -> Result<bool, String> {
        match wire {
            0 => Ok(false),
            1 => Ok(true),
            other => Err(format!("invalid bool byte {other}")),
        }
    }
}

// Staleness is the owning allocator's check at use, as for every Rid that crosses.
unsafe impl<'a, M> DescField<'a> for Rid<M> {
    type Wire = u64;
    fn decode(wire: u64, _arena: &'a [u8]) -> Result<Rid<M>, String> {
        Ok(Rid::from_raw(wire))
    }
}

unsafe impl<'a> DescField<'a> for &'a str {
    type Wire = WireSpan;
    fn decode(wire: WireSpan, arena: &'a [u8]) -> Result<&'a str, String> {
        let start = wire.offset as usize;
        let bytes = start
            .checked_add(wire.len as usize)
            .and_then(|end| arena.get(start..end))
            .ok_or_else(|| {
                format!(
                    "the {}-byte string at offset {start} runs past the {}-byte arena",
                    wire.len,
                    arena.len()
                )
            })?;
        std::str::from_utf8(bytes).map_err(|error| format!("invalid UTF-8: {error}"))
    }
}

unsafe impl<'a, E: BuckminsterFlags> DescField<'a> for Flags<E> {
    type Wire = u32;
    fn decode(wire: u32, _arena: &'a [u8]) -> Result<Flags<E>, String> {
        let raw = MaybeUninit::new(wire);
        // SAFETY: a u32's bytes, which is all a Flags set is; the validator reads them as that.
        unsafe {
            <Flags<E> as BuckminsterValidate>::buckminster_validate_raw(raw.as_ptr().cast())
        }?;
        Ok(Flags::from_bits(wire).expect("validated just above"))
    }
}

/// The DescField impl of a `#[buckminster_enum]` type, which its macro emits.
pub fn decode_enum<E: BuckminsterRepr>(wire: E::Repr) -> Result<E, String> {
    E::buckminster_from_raw(wire)
}

/// A mirrored struct's bytes on the wire, unvalidated. Opaque, with no safe constructor, so the only way to get one is reading it out of an arena: safe code can't hand `decode` uninitialized bytes.
#[repr(transparent)]
#[derive(Clone, Copy)]
pub struct MirrorBytes<T: Copy>(MaybeUninit<T>);

/// The DescField impl of a `Copy` `#[buckminster_struct]`, which its macro emits: the wire holds its repr(C) bytes, validated before they become a value.
pub fn decode_mirror<T: BuckminsterValidate + Copy>(wire: MirrorBytes<T>) -> Result<T, String> {
    // SAFETY: the local is aligned and holds size_of::<T>() initialized bytes (MirrorBytes only comes from an arena read); validate_raw reads them without forming a T.
    unsafe { T::buckminster_validate_raw(wire.0.as_ptr()) }?;
    // SAFETY: validated just above.
    Ok(unsafe { wire.0.assume_init() })
}

/// An optional field: absent at offset 0, otherwise its value's wire node at that offset.
unsafe impl<'a, T: DescField<'a>> DescField<'a> for Option<T> {
    type Wire = u32;
    fn decode(wire: u32, arena: &'a [u8]) -> Result<Option<T>, String> {
        if wire == 0 {
            return Ok(None);
        }
        let node = read_at::<T::Wire>(arena, wire as usize)?;
        T::decode(node, arena).map(Some)
    }
}

/// A descriptor's list field. The Rust tier builds one over a borrowed slice; a decoded one is a view over the arena, validated whole when decoded and read element by element after, so neither path allocates.
#[derive(Clone, Copy)]
pub struct DescList<'a, T> {
    source: ListSource<'a, T>,
}

#[derive(Clone, Copy)]
enum ListSource<'a, T> {
    Slice(&'a [T]),
    Wire {
        arena: &'a [u8],
        offset: u32,
        len: u32,
    },
}

impl<'a, T: DescField<'a>> DescList<'a, T> {
    /// A list over Rust-tier values.
    pub fn slice(items: &'a [T]) -> DescList<'a, T> {
        DescList {
            source: ListSource::Slice(items),
        }
    }

    /// The empty list.
    pub fn empty() -> DescList<'a, T> {
        DescList::slice(&[])
    }

    pub fn len(&self) -> usize {
        match self.source {
            ListSource::Slice(items) => items.len(),
            ListSource::Wire { len, .. } => len as usize,
        }
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    pub fn get(&self, index: usize) -> Option<T> {
        match self.source {
            ListSource::Slice(items) => items.get(index).copied(),
            ListSource::Wire { arena, offset, len } => {
                if index >= len as usize {
                    return None;
                }
                let at = offset as usize + index * size_of::<T::Wire>();
                let node = read_at::<T::Wire>(arena, at)
                    .expect("the whole list was bounds-checked at decode");
                Some(T::decode(node, arena).expect("every element was validated at decode"))
            }
        }
    }

    pub fn iter(&self) -> impl Iterator<Item = T> + '_ {
        (0..self.len()).map(|index| self.get(index).expect("index is below len"))
    }
}

unsafe impl<'a, T: DescField<'a>> DescField<'a> for DescList<'a, T> {
    type Wire = WireSpan;
    fn decode(wire: WireSpan, arena: &'a [u8]) -> Result<DescList<'a, T>, String> {
        let stride = size_of::<T::Wire>();
        for index in 0..wire.len as usize {
            let at = (wire.offset as usize)
                .checked_add(index * stride)
                .ok_or_else(|| format!("[{index}]: offset overflows"))?;
            let node =
                read_at::<T::Wire>(arena, at).map_err(|error| format!("[{index}]: {error}"))?;
            T::decode(node, arena).map_err(|error| format!("[{index}]: {error}"))?;
        }
        Ok(DescList {
            source: ListSource::Wire {
                arena,
                offset: wire.offset,
                len: wire.len,
            },
        })
    }
}

/// Prefixes a field's name onto an error from inside it, so a nested failure reads as its path: `vertex: buffers[2]: attributes[0]: format: invalid ...`.
pub fn at_field(field: &str, error: String) -> String {
    if error.starts_with('[') {
        format!("{field}{error}")
    } else {
        format!("{field}: {error}")
    }
}

/// The marker a descriptor's macro implements, so export parameters and the dump can tell descriptors from mirrors.
pub trait BuckminsterDescriptor<'a>: DescField<'a> {}

#[cfg(test)]
mod tests {
    use super::*;

    fn arena_with(nodes: &[(usize, &[u8])], len: usize) -> Vec<u8> {
        let mut arena = vec![0u8; len];
        for (offset, bytes) in nodes {
            arena[*offset..*offset + bytes.len()].copy_from_slice(bytes);
        }
        arena
    }

    fn span(offset: u32, len: u32) -> Vec<u8> {
        [offset.to_ne_bytes(), len.to_ne_bytes()].concat()
    }

    #[buckminster_test_support::test]
    fn strings_are_bounds_checked_and_utf8_validated() {
        let arena = arena_with(&[(8, "hé".as_bytes())], 16);
        let wire: WireSpan = read_at(&span(8, 3), 0).unwrap();
        assert_eq!(<&str as DescField>::decode(wire, &arena), Ok("hé"));
        let past = WireSpan { offset: 14, len: 4 };
        assert!(
            <&str as DescField>::decode(past, &arena)
                .unwrap_err()
                .contains("runs past")
        );
        let bad = arena_with(&[(8, &[0xff, 0xfe])], 16);
        assert!(
            <&str as DescField>::decode(WireSpan { offset: 8, len: 2 }, &bad)
                .unwrap_err()
                .contains("UTF-8")
        );
    }

    #[buckminster_test_support::test]
    fn lists_validate_every_element_up_front_and_read_lazily() {
        let arena = arena_with(&[(8, &[1, 0, 1])], 16);
        let list = DescList::<bool>::decode(WireSpan { offset: 8, len: 3 }, &arena).unwrap();
        assert_eq!(list.iter().collect::<Vec<_>>(), vec![true, false, true]);
        let bad = arena_with(&[(8, &[1, 7])], 16);
        let error = DescList::<bool>::decode(WireSpan { offset: 8, len: 2 }, &bad)
            .err()
            .unwrap();
        assert!(
            error.starts_with("[1]"),
            "the error names the element: {error}"
        );
        assert!(
            DescList::<u64>::decode(WireSpan { offset: 8, len: 2 }, &arena).is_err(),
            "a list running past the arena"
        );
    }

    #[buckminster_test_support::test]
    fn options_are_absent_at_zero_and_decoded_elsewhere() {
        let arena = arena_with(&[(12, &7u32.to_ne_bytes())], 16);
        assert_eq!(Option::<u32>::decode(0, &arena), Ok(None));
        assert_eq!(Option::<u32>::decode(12, &arena), Ok(Some(7)));
        assert!(Option::<u32>::decode(14, &arena).is_err());
    }
}
