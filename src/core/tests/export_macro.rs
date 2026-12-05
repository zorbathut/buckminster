//! Integration tests for the #[buckminster_export]/#[buckminster_struct] expansion: each probe fn covers one vocabulary shape, and the tests call the generated buckminster_* externs the way C# will, with raw pointers, spans and codes.

use buckminster_core::ffi::{
    FfiCode, FfiError, Flags, buckminster_enum, buckminster_export, buckminster_struct,
};
use buckminster_core::handle;
use buckminster_core::rid::Rid;

#[buckminster_struct]
#[repr(C)]
#[derive(Clone, Copy)]
struct ProbePair {
    a: u32,
    b: u32,
}

/// Byte length of a UTF-8 string argument.
#[buckminster_export]
fn probe_str_len(text: &str) -> Result<u64, FfiError> {
    Ok(text.len() as u64)
}

/// Sum of a scalar slice-in.
#[buckminster_export]
fn probe_slice_sum(values: &[u32]) -> Result<u64, FfiError> {
    Ok(values.iter().map(|value| u64::from(*value)).sum())
}

/// Fills a slice-out buffer with 1-based indices; returns the poll shape (written, remaining).
#[buckminster_export(ret_names(written, remaining))]
fn probe_fill(buf: &mut [u32], available: u32) -> Result<(u32, u32), FfiError> {
    let written = (buf.len() as u32).min(available);
    for (index, slot) in buf.iter_mut().take(written as usize).enumerate() {
        *slot = index as u32 + 1;
    }
    Ok((written, available - written))
}

/// Doubles a value in place (&mut scalar in-out).
#[buckminster_export]
fn probe_double(value: &mut u64) -> Result<(), FfiError> {
    *value *= 2;
    Ok(())
}

/// Negates a bool (bool param and bool return, both crossing as u8).
#[buckminster_export]
fn probe_toggle(flag: bool) -> Result<bool, FfiError> {
    Ok(!flag)
}

/// Sum of a struct passed by reference.
#[buckminster_export]
fn probe_pair_sum(pair: &ProbePair) -> Result<u64, FfiError> {
    Ok(u64::from(pair.a) + u64::from(pair.b))
}

/// Constructs a struct return value.
#[buckminster_export]
fn probe_pair_make(a: u32, b: u32) -> Result<ProbePair, FfiError> {
    Ok(ProbePair { a, b })
}

fn last_error() -> String {
    let mut len = usize::MAX;
    let ptr = unsafe { buckminster_core::ffi::buckminster_last_error_message(&mut len) };
    assert!(!ptr.is_null(), "expected a stored error message");
    let bytes = unsafe { std::slice::from_raw_parts(ptr, len) };
    std::str::from_utf8(bytes)
        .expect("error messages are UTF-8")
        .to_string()
}

#[buckminster_test_support::test]
fn str_in_valid_and_empty_and_null() {
    let text = "hello";
    let mut len = 0u64;
    let code = unsafe { buckminster_probe_str_len(text.as_ptr(), text.len(), &mut len) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(len, 5);

    // Empty span with a null pointer is the C# fixed-on-empty-array case and must succeed.
    let code = unsafe { buckminster_probe_str_len(std::ptr::null(), 0, &mut len) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(len, 0);

    let code = unsafe { buckminster_probe_str_len(std::ptr::null(), 3, &mut len) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    assert!(
        last_error().contains("null pointer with nonzero length"),
        "unexpected message: {}",
        last_error()
    );
}

#[buckminster_test_support::test]
fn str_in_rejects_invalid_utf8() {
    let bytes = [0xffu8, 0xfe];
    let mut len = 0u64;
    let code = unsafe { buckminster_probe_str_len(bytes.as_ptr(), bytes.len(), &mut len) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    assert!(
        last_error().contains("not valid UTF-8"),
        "unexpected message: {}",
        last_error()
    );
}

#[buckminster_test_support::test]
fn slice_in_sums_and_checks_null() {
    let values = [1u32, 2, 3, 4];
    let mut sum = 0u64;
    let code = unsafe { buckminster_probe_slice_sum(values.as_ptr(), values.len(), &mut sum) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(sum, 10);

    let code = unsafe { buckminster_probe_slice_sum(std::ptr::null(), 0, &mut sum) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(sum, 0);

    let code = unsafe { buckminster_probe_slice_sum(std::ptr::null(), 2, &mut sum) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
}

#[buckminster_test_support::test]
fn slice_out_fills_and_returns_the_poll_tuple() {
    let mut buf = [0u32; 3];
    let mut written = 0u32;
    let mut remaining = 0u32;
    let code = unsafe {
        buckminster_probe_fill(buf.as_mut_ptr(), buf.len(), 5, &mut written, &mut remaining)
    };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(written, 3);
    assert_eq!(remaining, 2);
    assert_eq!(buf, [1, 2, 3]);

    // Zero-capacity with a null buffer is legal (the size-probe call pattern).
    let code =
        unsafe { buckminster_probe_fill(std::ptr::null_mut(), 0, 5, &mut written, &mut remaining) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(written, 0);
    assert_eq!(remaining, 5);
}

#[buckminster_test_support::test]
fn ref_in_out_doubles_and_checks_null() {
    let mut value = 21u64;
    let code = unsafe { buckminster_probe_double(&mut value) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(value, 42);

    let code = unsafe { buckminster_probe_double(std::ptr::null_mut()) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    assert!(
        last_error().contains("value is null"),
        "unexpected message: {}",
        last_error()
    );
}

#[buckminster_test_support::test]
fn bool_crosses_as_u8_both_directions() {
    let mut out = 7u8;
    let code = unsafe { buckminster_probe_toggle(0, &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out, 1);

    // Any nonzero input reads as true (C convention), and false writes exactly 0.
    let code = unsafe { buckminster_probe_toggle(3, &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out, 0);
}

#[buckminster_test_support::test]
fn struct_ref_in_and_struct_return() {
    let pair = ProbePair { a: 40, b: 2 };
    let mut sum = 0u64;
    let code = unsafe { buckminster_probe_pair_sum(&pair, &mut sum) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(sum, 42);

    let code = unsafe { buckminster_probe_pair_sum(std::ptr::null(), &mut sum) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    assert!(
        last_error().contains("pair is null"),
        "unexpected message: {}",
        last_error()
    );

    let mut made = ProbePair { a: 0, b: 0 };
    let code = unsafe { buckminster_probe_pair_make(6, 7, &mut made) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!((made.a, made.b), (6, 7));
}

/// Fills a mirror-element slice-out buffer.
#[buckminster_export(ret_names(written))]
fn probe_pairs_fill(buf: &mut [ProbePair]) -> Result<u32, FfiError> {
    for (index, slot) in buf.iter_mut().enumerate() {
        *slot = ProbePair {
            a: index as u32,
            b: index as u32 * 10,
        };
    }
    Ok(buf.len() as u32)
}

/// Swaps a struct's fields in place (&mut Struct in-out).
#[buckminster_export]
fn probe_pair_swap(pair: &mut ProbePair) -> Result<(), FfiError> {
    std::mem::swap(&mut pair.a, &mut pair.b);
    Ok(())
}

#[buckminster_test_support::test]
fn mirror_slice_out_fills_structs() {
    let mut buf = [ProbePair { a: 99, b: 99 }; 2];
    let mut written = 0u32;
    let code = unsafe { buckminster_probe_pairs_fill(buf.as_mut_ptr(), buf.len(), &mut written) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(written, 2);
    assert_eq!((buf[1].a, buf[1].b), (1, 10));
}

#[buckminster_test_support::test]
fn mirror_ref_in_out_mutates_in_place() {
    let mut pair = ProbePair { a: 1, b: 2 };
    let code = unsafe { buckminster_probe_pair_swap(&mut pair) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!((pair.a, pair.b), (2, 1));

    let code = unsafe { buckminster_probe_pair_swap(std::ptr::null_mut()) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
}

/// Round-trips a Rid handle (plain u64 across the boundary).
#[buckminster_export]
fn probe_rid_roundtrip(rid: Rid<handle::Demesne>) -> Result<Rid<handle::Demesne>, FfiError> {
    Ok(rid)
}

#[buckminster_test_support::test]
fn rid_round_trips_as_plain_u64() {
    let mut out = 0u64;
    let code = unsafe { buckminster_probe_rid_roundtrip(0x1234_5678_9abc_def0, &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out, 0x1234_5678_9abc_def0);
}

/// Doubles a value with the plain (infallible) form; the rails can still report Panic and marshaling errors.
#[buckminster_export]
fn probe_plain_double(value: u32) -> u64 {
    u64::from(value) * 2
}

#[buckminster_test_support::test]
fn plain_form_returns_through_out_param() {
    let mut out = 0u64;
    let code = unsafe { buckminster_probe_plain_double(21, &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out, 42);
}

#[buckminster_enum]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum ProbeMode {
    Alpha = 1,
    Beta = 2,
}

/// Echoes an enum's discriminant (enum-by-value param, crossing as its repr).
#[buckminster_export]
fn probe_mode_value(mode: ProbeMode) -> u32 {
    mode as u32
}

/// Echoes an enum (enum-by-value param and return, the return written through a typed out-param).
#[buckminster_export]
fn probe_mode_echo(mode: ProbeMode) -> ProbeMode {
    mode
}

#[buckminster_test_support::test]
fn enum_return_writes_its_discriminant() {
    // Starts at the other variant, so a skipped write can't pass.
    let mut out = ProbeMode::Alpha;
    let code = unsafe { buckminster_probe_mode_echo(2, &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out as u32, 2);
}

// Covers the signed literal branch of the generated BuckminsterRepr match and i32-side validation.
#[buckminster_enum]
#[repr(i32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum ProbeSigned {
    Minus = -1,
    Plus = 1,
}

/// Echoes a signed enum's discriminant.
#[buckminster_export]
fn probe_signed_value(mode: ProbeSigned) -> i32 {
    mode as i32
}

#[buckminster_test_support::test]
fn signed_enum_param_validates_discriminants() {
    let mut out = 0i32;
    let code = unsafe { buckminster_probe_signed_value(-1, &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out, -1);

    let code = unsafe { buckminster_probe_signed_value(0, &mut out) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    assert!(
        last_error().contains("invalid ProbeSigned discriminant 0"),
        "unexpected message: {}",
        last_error()
    );
}

#[buckminster_test_support::test]
fn enum_param_validates_discriminants() {
    let mut out = 0u32;
    let code = unsafe { buckminster_probe_mode_value(2, &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out, 2);

    let code = unsafe { buckminster_probe_mode_value(7, &mut out) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    assert!(
        last_error().contains("invalid ProbeMode discriminant 7"),
        "unexpected message: {}",
        last_error()
    );
}

#[buckminster_struct]
#[repr(C)]
#[derive(Clone, Copy)]
struct ProbeTagged {
    mode: ProbeMode,
    value: u32,
}

// The u8 forces interior padding before the nested struct, so the nested walk lands on a real offset.
#[buckminster_struct]
#[repr(C)]
#[derive(Clone, Copy)]
struct ProbeNested {
    tag: u8,
    inner: ProbeTagged,
}

/// Reads an enum-bearing struct by reference.
#[buckminster_export]
fn probe_tagged_value(tagged: &ProbeTagged) -> Result<u32, FfiError> {
    Ok(tagged.mode as u32 * 100 + tagged.value)
}

/// Flips the enum in place (&mut Struct in-out, validated on entry).
#[buckminster_export]
fn probe_tagged_flip(tagged: &mut ProbeTagged) -> Result<(), FfiError> {
    tagged.mode = match tagged.mode {
        ProbeMode::Alpha => ProbeMode::Beta,
        ProbeMode::Beta => ProbeMode::Alpha,
    };
    Ok(())
}

/// Sums an enum-bearing slice-in.
#[buckminster_export]
fn probe_tagged_sum(items: &[ProbeTagged]) -> Result<u32, FfiError> {
    Ok(items
        .iter()
        .map(|item| item.mode as u32 * 100 + item.value)
        .sum())
}

/// Reads a nested enum-bearing struct by reference.
#[buckminster_export]
fn probe_nested_value(nested: &ProbeNested) -> Result<u32, FfiError> {
    Ok(u32::from(nested.tag) * 1000 + nested.inner.mode as u32 * 100 + nested.inner.value)
}

// Raw byte images of the probe structs, so an invalid discriminant is only ever bytes, never a Rust enum value (which would be UB). u32 words give 4-byte alignment.
fn tagged_words(mode: u32, value: u32) -> [u32; 2] {
    assert_eq!(std::mem::size_of::<ProbeTagged>(), 8);
    let mut words = [0u32; 2];
    write_at(&mut words, std::mem::offset_of!(ProbeTagged, mode), mode);
    write_at(&mut words, std::mem::offset_of!(ProbeTagged, value), value);
    words
}

fn nested_words(tag: u8, mode: u32, value: u32) -> [u32; 3] {
    assert_eq!(std::mem::size_of::<ProbeNested>(), 12);
    let mut words = [0u32; 3];
    write_at(&mut words, std::mem::offset_of!(ProbeNested, tag), tag);
    let inner = std::mem::offset_of!(ProbeNested, inner);
    write_at(
        &mut words,
        inner + std::mem::offset_of!(ProbeTagged, mode),
        mode,
    );
    write_at(
        &mut words,
        inner + std::mem::offset_of!(ProbeTagged, value),
        value,
    );
    words
}

fn write_at<T: Copy>(words: &mut [u32], offset: usize, value: T) {
    assert!(offset + std::mem::size_of::<T>() <= std::mem::size_of_val(words));
    unsafe {
        words
            .as_mut_ptr()
            .cast::<u8>()
            .add(offset)
            .cast::<T>()
            .write_unaligned(value)
    };
}

#[buckminster_test_support::test]
fn enum_field_in_a_struct_ref_validates_before_the_reference_forms() {
    let mut out = 0u32;
    let words = tagged_words(2, 5);
    let code = unsafe { buckminster_probe_tagged_value(words.as_ptr().cast(), &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out, 205);

    let words = tagged_words(7, 5);
    let code = unsafe { buckminster_probe_tagged_value(words.as_ptr().cast(), &mut out) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    assert!(
        last_error().contains(
            "buckminster_probe_tagged_value: tagged: mode: invalid ProbeMode discriminant 7"
        ),
        "unexpected message: {}",
        last_error()
    );
}

#[buckminster_test_support::test]
fn enum_field_in_a_struct_ref_in_out_validates_on_entry() {
    let mut words = tagged_words(1, 0);
    let code = unsafe { buckminster_probe_tagged_flip(words.as_mut_ptr().cast()) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(words, tagged_words(2, 0));

    let mut words = tagged_words(9, 0);
    let code = unsafe { buckminster_probe_tagged_flip(words.as_mut_ptr().cast()) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    assert!(
        last_error().contains("tagged: mode: invalid ProbeMode discriminant 9"),
        "unexpected message: {}",
        last_error()
    );
    assert_eq!(
        words,
        tagged_words(9, 0),
        "a rejected in-out value is left untouched"
    );
}

#[buckminster_test_support::test]
fn enum_field_in_a_slice_in_validates_every_element_before_the_slice_forms() {
    let mut out = 0u32;
    let items = [tagged_words(1, 1), tagged_words(2, 2)];
    let code =
        unsafe { buckminster_probe_tagged_sum(items.as_ptr().cast(), items.len(), &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out, 101 + 202);

    let items = [tagged_words(1, 1), tagged_words(9, 2)];
    let code =
        unsafe { buckminster_probe_tagged_sum(items.as_ptr().cast(), items.len(), &mut out) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    assert!(
        last_error().contains("items: [1]: mode: invalid ProbeMode discriminant 9"),
        "unexpected message: {}",
        last_error()
    );

    // The empty-slice path stays a no-op with no pointer to validate.
    let code = unsafe { buckminster_probe_tagged_sum(std::ptr::null(), 0, &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out, 0);
}

#[buckminster_test_support::test]
fn nested_struct_fields_validate_with_the_full_path() {
    let mut out = 0u32;
    let words = nested_words(3, 2, 4);
    let code = unsafe { buckminster_probe_nested_value(words.as_ptr().cast(), &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out, 3204);

    let words = nested_words(3, 7, 4);
    let code = unsafe { buckminster_probe_nested_value(words.as_ptr().cast(), &mut out) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    assert!(
        last_error().contains("nested: inner: mode: invalid ProbeMode discriminant 7"),
        "unexpected message: {}",
        last_error()
    );
}

#[buckminster_enum(flags)]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum ProbeBits {
    Low = 1,
    High = 4,
}

/// Echoes a flag set's bits (a Flags<E> param crosses by value as its u32).
#[buckminster_export]
fn probe_bits_value(bits: Flags<ProbeBits>) -> u32 {
    bits.bits()
}

#[buckminster_struct]
#[repr(C)]
#[derive(Clone, Copy)]
struct ProbeFlagged {
    value: u32,
    bits: Flags<ProbeBits>,
}

/// Reads a struct carrying a flag-set field.
#[buckminster_export]
fn probe_flagged_value(flagged: &ProbeFlagged) -> Result<u32, FfiError> {
    Ok(flagged.value * 100 + flagged.bits.bits())
}

#[buckminster_test_support::test]
fn flags_remove_clears_only_its_own_bit() {
    let mut set = ProbeBits::Low | ProbeBits::High;
    set.remove(ProbeBits::Low);
    assert_eq!(set, Flags::from(ProbeBits::High));
    set.remove(ProbeBits::Low);
    assert_eq!(set, Flags::from(ProbeBits::High));
    set.remove(ProbeBits::High);
    assert_eq!(set, Flags::empty());
}

#[buckminster_test_support::test]
fn flags_param_accepts_any_declared_set_and_rejects_undeclared_bits() {
    let mut out = 99u32;
    let sets = [
        Flags::empty(),
        Flags::from(ProbeBits::Low),
        Flags::from(ProbeBits::High),
        ProbeBits::Low | ProbeBits::High,
    ];
    for set in sets {
        let code = unsafe { buckminster_probe_bits_value(set.bits(), &mut out) };
        assert_eq!(code, FfiCode::Ok as i32, "set {set:?}");
        assert_eq!(out, set.bits());
    }

    let code = unsafe { buckminster_probe_bits_value(0x12, &mut out) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    let message = last_error();
    assert!(
        message.contains("buckminster_probe_bits_value: bits:"),
        "unexpected message: {message}"
    );
    assert!(
        message.contains("ProbeBits"),
        "unexpected message: {message}"
    );
    assert!(message.contains("0x12"), "unexpected message: {message}");
}

#[buckminster_test_support::test]
fn flags_field_in_a_struct_ref_validates_with_its_field_path() {
    assert_eq!(std::mem::size_of::<ProbeFlagged>(), 8);
    let mut out = 0u32;
    let mut words = [0u32; 2];
    write_at(&mut words, std::mem::offset_of!(ProbeFlagged, value), 3u32);
    write_at(&mut words, std::mem::offset_of!(ProbeFlagged, bits), 5u32);
    let code = unsafe { buckminster_probe_flagged_value(words.as_ptr().cast(), &mut out) };
    assert_eq!(code, FfiCode::Ok as i32);
    assert_eq!(out, 305);

    write_at(&mut words, std::mem::offset_of!(ProbeFlagged, bits), 2u32);
    let code = unsafe { buckminster_probe_flagged_value(words.as_ptr().cast(), &mut out) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    let message = last_error();
    assert!(
        message.contains("buckminster_probe_flagged_value: flagged: bits:"),
        "unexpected message: {message}"
    );
    assert!(
        message.contains("ProbeBits"),
        "unexpected message: {message}"
    );
}

#[buckminster_struct]
#[repr(C)]
#[derive(Clone, Copy)]
struct ProbeSwitch {
    value: u32,
    on: bool,
}

/// Reads a struct carrying a bool field.
#[buckminster_export]
fn probe_switch_value(switch: &ProbeSwitch) -> Result<u32, FfiError> {
    Ok(switch.value * 10 + u32::from(switch.on))
}

#[buckminster_test_support::test]
fn bool_field_in_a_struct_ref_accepts_zero_and_one_and_rejects_other_bytes() {
    assert_eq!(std::mem::size_of::<ProbeSwitch>(), 8);
    let mut out = 0u32;
    let mut words = [0u32; 2];
    write_at(&mut words, std::mem::offset_of!(ProbeSwitch, value), 4u32);
    for (byte, expected) in [(0u8, 40u32), (1, 41)] {
        write_at(&mut words, std::mem::offset_of!(ProbeSwitch, on), byte);
        let code = unsafe { buckminster_probe_switch_value(words.as_ptr().cast(), &mut out) };
        assert_eq!(code, FfiCode::Ok as i32, "byte {byte}");
        assert_eq!(out, expected);
    }

    write_at(&mut words, std::mem::offset_of!(ProbeSwitch, on), 2u8);
    let code = unsafe { buckminster_probe_switch_value(words.as_ptr().cast(), &mut out) };
    assert_eq!(code, FfiCode::InvalidArgument as i32);
    let message = last_error();
    assert!(
        message.contains("buckminster_probe_switch_value: switch: on:"),
        "unexpected message: {message}"
    );
    assert!(message.contains("bool"), "unexpected message: {message}");
}

#[buckminster_test_support::test]
fn bool_field_writes_one_wire_byte() {
    use buckminster_core::ffi::BuckminsterWire;
    let mut out = [0u8; 8];
    ProbeSwitch { value: 3, on: true }.buckminster_write_wire(&mut out);
    assert_eq!(out[std::mem::offset_of!(ProbeSwitch, on)], 1);
    assert_eq!(&out[..4], &3u32.to_ne_bytes());
}

#[buckminster_struct]
#[repr(C)]
#[derive(Clone, Copy)]
struct ProbeHandled {
    tag: u32,
    demesne: Rid<handle::Demesne>,
}

/// Reads a struct carrying a RID field.
#[buckminster_export]
fn probe_handled_raw(handled: &ProbeHandled) -> Result<u64, FfiError> {
    Ok(handled.demesne.raw() ^ u64::from(handled.tag))
}

#[buckminster_test_support::test]
fn rid_field_in_a_struct_ref_crosses_every_raw_value() {
    assert_eq!(std::mem::size_of::<ProbeHandled>(), 16);
    assert_eq!(std::mem::offset_of!(ProbeHandled, demesne), 8);
    let mut words = [0u32; 4];
    write_at(&mut words, std::mem::offset_of!(ProbeHandled, tag), 5u32);
    // Validation accepts any bit pattern, the null handle and garbage included: staleness is the owning allocator's call, at use.
    for raw in [0u64, 0x0123_4567_89ab_cdef, u64::MAX] {
        write_at(&mut words, std::mem::offset_of!(ProbeHandled, demesne), raw);
        let mut out = 0u64;
        let code = unsafe { buckminster_probe_handled_raw(words.as_ptr().cast(), &mut out) };
        assert_eq!(code, FfiCode::Ok as i32, "{raw:#x}");
        assert_eq!(out, raw ^ 5);
    }
}

#[buckminster_test_support::test]
fn rid_field_writes_its_raw_value_to_the_wire() {
    use buckminster_core::ffi::BuckminsterWire;
    let mut out = [0u8; 16];
    ProbeHandled {
        tag: 3,
        demesne: Rid::from_raw(0x0123_4567_89ab_cdef),
    }
    .buckminster_write_wire(&mut out);
    assert_eq!(&out[..4], &3u32.to_ne_bytes());
    assert_eq!(&out[4..8], &[0u8; 4], "padding stays zero");
    assert_eq!(&out[8..], &0x0123_4567_89ab_cdef_u64.to_ne_bytes());
}
