//! Permanent test-only #[buckminster_object] probes: two object kinds and two roots that exercise every object-binding and placement arm on every target, wasm included, where the RLL (the production consumer) doesn't run yet. TestObject is a resource (it ends by Destroy, or by its own consume); TestPart is a transient (it ends only by being consumed, by itself or by a TestObject). TestRoot hands out both and a child root, TestRootChild, which carries a placed export. Their state lives in a demesne state slot, attached on first use. Their C# classes are internal, so they appear in no public API.

use crate::demesne::{Demesne, with_demesne};
use crate::ffi::{
    FfiCode, FfiError, buckminster_descriptor, buckminster_export, buckminster_object,
};
use crate::handle;
use crate::logging::LogLevel;
use crate::rid::{Rid, RidAllocator};

pub(crate) struct ProbeState {
    objects: RidAllocator<handle::TestObject, TestObjectEntry>,
    parts: RidAllocator<handle::TestPart, TestPartEntry>,
}

pub(crate) struct TestObjectEntry {
    value: u64,
    limit: Option<u32>,
    level: LogLevel,
}

pub(crate) struct TestPartEntry {
    value: u32,
}

// A TestObject method may read or consume TestParts, so its ctx carries the parts registry (a split borrow beside the objects one).
pub(crate) struct TestObjectCtx<'a> {
    parts: &'a mut RidAllocator<handle::TestPart, TestPartEntry>,
}

// A TestPart create may read or consume the TestObject it is placed on, so its ctx carries the objects registry.
pub(crate) struct TestPartCtx<'a> {
    objects: &'a mut RidAllocator<handle::TestObject, TestObjectEntry>,
}

crate::buckminster_roots!(
    /// A probe root: its identity is the demesne, and it hands out the probe objects.
    internal TestRoot(child: TestRootChild),
    /// A probe child root, handed out by TestRoot.
    internal TestRootChild,
);

fn probe_state(d: &mut Demesne) -> &mut ProbeState {
    if d.state::<ProbeState>().is_none() {
        d.insert_state(ProbeState {
            objects: RidAllocator::new("core::test_objects"),
            parts: RidAllocator::new("core::test_parts"),
        });
    }
    d.state_mut::<ProbeState>()
        .expect("the probe state was attached just above")
}

pub(crate) fn test_object_children(
    _demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut RidAllocator<handle::TestObject, TestObjectEntry>,
    TestObjectCtx<'_>,
)> {
    let ProbeState { objects, parts } = probe_state(d);
    Some((objects, TestObjectCtx { parts }))
}

pub(crate) fn test_part_children(
    _demesne: Rid<handle::Demesne>,
    d: &mut Demesne,
) -> Option<(
    &mut RidAllocator<handle::TestPart, TestPartEntry>,
    TestPartCtx<'_>,
)> {
    let ProbeState { objects, parts } = probe_state(d);
    Some((parts, TestPartCtx { objects }))
}

fn object_error(name: &str, rid: Rid<handle::TestObject>, why: impl std::fmt::Display) -> FfiError {
    FfiError::new(
        FfiCode::InvalidArgument,
        format!("{name}: invalid test object handle {:#x}: {why}", rid.raw()),
    )
}

fn part_error(name: &str, rid: Rid<handle::TestPart>, why: impl std::fmt::Display) -> FfiError {
    FfiError::new(
        FfiCode::InvalidArgument,
        format!("{name}: invalid test part handle {:#x}: {why}", rid.raw()),
    )
}

/// A probe object holding a running value.
#[buckminster_object(prefix = test_object, marker = crate::handle::TestObject, access = crate::probe::test_object_children, cs_class(internal))]
impl TestObjectEntry {
    /// Creates a probe object starting at `start`.
    #[object(create(on = TestRoot, name = create_object))]
    fn create(_ctx: TestObjectCtx<'_>, start: u64) -> TestObjectEntry {
        TestObjectEntry {
            value: start,
            limit: None,
            level: LogLevel::Info,
        }
    }

    /// Adds `amount` `times` times; `times` has an authored default.
    #[expect(unused_variables)]
    fn add(
        &mut self,
        object: Rid<handle::TestObject>,
        ctx: TestObjectCtx<'_>,
        amount: u32,
        #[buckminster(default = 2)] times: u32,
    ) {
        self.value += u64::from(amount) * u64::from(times);
    }

    /// Adds the string's UTF-8 byte length.
    #[expect(unused_variables)]
    fn add_text(&mut self, object: Rid<handle::TestObject>, ctx: TestObjectCtx<'_>, text: &str) {
        self.value += text.len() as u64;
    }

    /// Adds the sum of the bytes.
    #[expect(unused_variables)]
    fn add_bytes(&mut self, object: Rid<handle::TestObject>, ctx: TestObjectCtx<'_>, bytes: &[u8]) {
        self.value += bytes.iter().map(|byte| u64::from(*byte)).sum::<u64>();
    }

    /// Adds the level's discriminant; Warn by default.
    #[expect(unused_variables)]
    fn add_level(
        &mut self,
        object: Rid<handle::TestObject>,
        ctx: TestObjectCtx<'_>,
        #[buckminster(default = Warn)] level: LogLevel,
    ) {
        self.value += level as u64;
        self.level = level;
    }

    /// Adds 1 when `flag` is present and true, 2 when present and false, nothing when absent; `scale` multiplies, and an absent Option ahead of a mandatory parameter is a plain nullable one.
    #[expect(unused_variables)]
    fn add_flag(
        &mut self,
        object: Rid<handle::TestObject>,
        ctx: TestObjectCtx<'_>,
        flag: Option<bool>,
        scale: u32,
    ) {
        self.value += u64::from(scale)
            * match flag {
                Some(true) => 1,
                Some(false) => 2,
                None => 0,
            };
    }

    /// The level last added.
    #[object(getter)]
    #[expect(unused_variables)]
    fn level(&mut self, object: Rid<handle::TestObject>, ctx: TestObjectCtx<'_>) -> LogLevel {
        self.level
    }

    /// Sets or clears the optional limit.
    #[expect(unused_variables)]
    fn set_limit(
        &mut self,
        object: Rid<handle::TestObject>,
        ctx: TestObjectCtx<'_>,
        limit: Option<u32>,
    ) {
        self.limit = limit;
    }

    /// Adds a part's value, leaving the part alive.
    #[expect(unused_variables)]
    fn add_part(
        &mut self,
        object: Rid<handle::TestObject>,
        ctx: TestObjectCtx<'_>,
        part: Rid<handle::TestPart>,
    ) -> Result<(), FfiError> {
        let found = ctx
            .parts
            .try_get(part)
            .map_err(|why| part_error("test_object_add_part", part, why))?;
        self.value += u64::from(found.value);
        Ok(())
    }

    /// Consumes every part passed, adding their values: all of them or, when any is stale, foreign or repeated, none.
    #[expect(unused_variables)]
    fn absorb_parts(
        &mut self,
        object: Rid<handle::TestObject>,
        ctx: TestObjectCtx<'_>,
        #[buckminster(consumes)] parts: &[Rid<handle::TestPart>],
    ) -> Result<(), FfiError> {
        let removed = ctx.parts.remove_all(parts).map_err(|(position, why)| {
            part_error(
                &format!("test_object_absorb_parts: parts[{position}]"),
                parts[position],
                why,
            )
        })?;
        self.value += removed
            .iter()
            .map(|part| u64::from(part.value))
            .sum::<u64>();
        Ok(())
    }

    /// The running value.
    #[object(getter)]
    #[expect(unused_variables)]
    fn value(&mut self, object: Rid<handle::TestObject>, ctx: TestObjectCtx<'_>) -> u64 {
        self.value
    }

    /// Whether a limit is set.
    #[object(getter)]
    #[expect(unused_variables)]
    fn has_limit(&mut self, object: Rid<handle::TestObject>, ctx: TestObjectCtx<'_>) -> bool {
        self.limit.is_some()
    }

    /// Plumbing-only: adds 1000. Absent from the binding's class.
    #[object(internal)]
    #[expect(unused_variables)]
    fn poke(&mut self, object: Rid<handle::TestObject>, ctx: TestObjectCtx<'_>) {
        self.value += 1000;
    }

    /// Ends the object, returning its final value.
    #[object(consume)]
    #[expect(unused_variables)]
    fn finish(self, object: Rid<handle::TestObject>, ctx: TestObjectCtx<'_>) -> u64 {
        self.value
    }

    /// Destroys the object.
    #[object(destroy)]
    fn destroy(self) {}
}

/// A probe transient: it has no destroy, and ends only by being consumed.
#[buckminster_object(prefix = test_part, marker = crate::handle::TestPart, access = crate::probe::test_part_children, cs_class(internal))]
impl TestPartEntry {
    /// Creates a part holding `value`.
    #[object(create(on = TestRoot, name = create_part))]
    fn create(_ctx: TestPartCtx<'_>, value: u32) -> TestPartEntry {
        TestPartEntry { value }
    }

    /// Creates a part holding the object's value plus `extra`, leaving the object alive.
    #[object(create(on = object, name = make_part))]
    fn make(
        ctx: TestPartCtx<'_>,
        object: Rid<handle::TestObject>,
        extra: u32,
    ) -> Result<TestPartEntry, FfiError> {
        let found = ctx
            .objects
            .try_get(object)
            .map_err(|why| object_error("test_part_make", object, why))?;
        let value = u32::try_from(found.value)
            .ok()
            .and_then(|value| value.checked_add(extra))
            .ok_or_else(|| {
                FfiError::new(
                    FfiCode::InvalidArgument,
                    format!(
                        "test_part_make: {} + {extra} does not fit a part",
                        found.value
                    ),
                )
            })?;
        Ok(TestPartEntry { value })
    }

    /// Ends the object and creates a part holding its value.
    #[object(create(on = object, name = harvest))]
    fn harvest(
        ctx: TestPartCtx<'_>,
        #[buckminster(consumes)] object: Rid<handle::TestObject>,
    ) -> Result<TestPartEntry, FfiError> {
        let removed = ctx
            .objects
            .remove(object)
            .map_err(|why| object_error("test_part_harvest", object, why))?;
        // A value too large for a part truncates; harvest's subject is the consume, and failing after the removal would break all-or-none.
        Ok(TestPartEntry {
            value: removed.value as u32,
        })
    }

    /// Creates a part holding `value`, or no part when it is zero (a domain outcome, not an error).
    #[object(create(on = TestRoot, name = maybe_part, optional))]
    fn maybe(_ctx: TestPartCtx<'_>, value: u32) -> Option<TestPartEntry> {
        (value != 0).then_some(TestPartEntry { value })
    }

    /// The part's value.
    #[object(getter)]
    #[expect(unused_variables)]
    fn value(&mut self, part: Rid<handle::TestPart>, ctx: TestPartCtx<'_>) -> u32 {
        self.value
    }

    /// Ends the part, returning its value.
    #[object(consume)]
    #[expect(unused_variables)]
    fn seal(self, part: Rid<handle::TestPart>, ctx: TestPartCtx<'_>) -> u32 {
        self.value
    }
}

/// How many probe objects are live in the demesne, plus `offset` (default 0); placed on the child root.
#[buckminster_export(on = TestRootChild, name = object_count)]
fn test_root_object_count(
    demesne: Rid<handle::Demesne>,
    #[buckminster(default = 0)] offset: u32,
) -> Result<u32, FfiError> {
    with_demesne(
        demesne,
        |d| Ok(probe_state(d).objects.len() as u32 + offset),
    )
}

/// Permanent test-only export: digests two optional parameters into one number (`value + 1` or 0, times 10, plus the level's discriminant or 0), exercising Option parameters of both inner kinds.
#[buckminster_export]
fn test_option_digest(value: Option<u32>, level: Option<LogLevel>) -> u64 {
    let value = value.map_or(0, |value| u64::from(value) + 1);
    let level = level.map_or(0, |level| level as u64);
    value * 10 + level
}

/// Permanent test-only export at the widest arity and with f32 parameters, so the wasm cells prove that pinvoke shape before a production export relies on it.
#[allow(clippy::too_many_arguments)]
#[buckminster_export]
fn test_arity(a: f32, b: f32, c: f32, d: f32, e: u32, f: f32, g: f32, h: f64) -> f64 {
    f64::from(a)
        + f64::from(b) * 2.0
        + f64::from(c) * 3.0
        + f64::from(d) * 4.0
        + f64::from(e) * 5.0
        + f64::from(f) * 6.0
        + f64::from(g) * 7.0
        + h * 8.0
}

/// Permanent test-only descriptor: one entry of TestDescriptor's list, and its optional extra.
#[buckminster_descriptor]
#[derive(Clone, Copy)]
pub struct TestDescItem<'a> {
    pub label: &'a str,
    #[buckminster(default = 1)]
    pub weight: u32,
}

/// Permanent test-only descriptor whose every field has a default, so bindings default the whole nested value; its lifetime rides a PhantomData, which stays off the wire.
#[buckminster_descriptor]
#[derive(Clone, Copy)]
pub struct TestDescFlat<'a> {
    #[buckminster(default = Info)]
    pub level: LogLevel,
    #[buckminster(default = 2.5)]
    pub ratio: f32,
    pub lifetime: std::marker::PhantomData<&'a ()>,
}

/// Permanent test-only descriptor exercising every field kind: scalars, a bool, a flag set, an object handle, a string, a nested descriptor, a mirrored leaf, lists of descriptors and of leaves, and optionals of a scalar and of a descriptor.
#[buckminster_descriptor]
#[derive(Clone, Copy)]
pub struct TestDescriptor<'a> {
    pub count: u32,
    pub flag: bool,
    pub bits: crate::ffi::Flags<crate::TestBits>,
    pub object: Rid<handle::TestObject>,
    pub name: &'a str,
    pub flat: TestDescFlat<'a>,
    pub leaf: crate::TestInner,
    pub items: crate::ffi::desc::DescList<'a, TestDescItem<'a>>,
    pub leaves: crate::ffi::desc::DescList<'a, crate::TestInner>,
    pub limit: Option<u32>,
    pub extra: Option<TestDescItem<'a>>,
    pub weights: crate::ffi::desc::DescList<'a, u32>,
    pub slots: crate::ffi::desc::DescList<'a, Option<TestDescItem<'a>>>,
}

fn render_item(item: TestDescItem<'_>) -> String {
    format!("{}x{}", item.label, item.weight)
}

/// Permanent test-only export: renders what Rust decoded from a TestDescriptor as text into `out` and returns the text's full length (writing only what fits), so tests compare every field exactly.
#[buckminster_export]
fn test_descriptor_echo(descriptor: TestDescriptor<'_>, out: &mut [u8]) -> usize {
    let items: Vec<String> = descriptor.items.iter().map(render_item).collect();
    let leaves: Vec<String> = descriptor
        .leaves
        .iter()
        .map(|leaf| format!("{:?}/{}", leaf.level, leaf.value))
        .collect();
    let weights: Vec<String> = descriptor
        .weights
        .iter()
        .map(|weight| weight.to_string())
        .collect();
    let slots: Vec<String> = descriptor
        .slots
        .iter()
        .map(|slot| slot.map_or("none".to_string(), render_item))
        .collect();
    let text = format!(
        "count={} flag={} bits={} object={} name={} flat={:?}/{} leaf={:?}/{}/{} items=[{}] leaves=[{}] limit={:?} extra={} weights=[{}] slots=[{}]",
        descriptor.count,
        descriptor.flag,
        descriptor.bits.bits(),
        descriptor.object.raw(),
        descriptor.name,
        descriptor.flat.level,
        descriptor.flat.ratio,
        descriptor.leaf.level,
        descriptor.leaf.value,
        descriptor.leaf.flag,
        items.join(","),
        leaves.join(","),
        descriptor.limit,
        descriptor.extra.map_or("none".to_string(), render_item),
        weights.join(","),
        slots.join(","),
    );
    let written = text.len().min(out.len());
    out[..written].copy_from_slice(&text.as_bytes()[..written]);
    text.len()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::ffi::desc::DescList;

    // The Rust tier builds descriptors over borrowed slices and calls the idiomatic fn directly, never touching an arena.
    #[buckminster_test_support::test]
    fn rust_tier_descriptors_build_over_slices() {
        let items = [TestDescItem {
            label: "a",
            weight: 2,
        }];
        let weights = [4, 5];
        let slots = [
            None,
            Some(TestDescItem {
                label: "s",
                weight: 1,
            }),
        ];
        let descriptor = TestDescriptor {
            count: 1,
            flag: false,
            bits: crate::ffi::Flags::from_bits(0).expect("the empty set is valid"),
            object: Rid::NULL,
            name: "rust",
            flat: TestDescFlat {
                level: LogLevel::Info,
                ratio: 1.0,
                lifetime: std::marker::PhantomData,
            },
            leaf: crate::TestInner {
                level: LogLevel::Warn,
                value: 3,
                bits: crate::ffi::Flags::from_bits(0).expect("the empty set is valid"),
                flag: false,
                demesne: Rid::NULL,
            },
            items: DescList::slice(&items),
            leaves: DescList::empty(),
            limit: None,
            extra: None,
            weights: DescList::slice(&weights),
            slots: DescList::slice(&slots),
        };
        let mut out = [0u8; 512];
        let length = test_descriptor_echo(descriptor, &mut out);
        let text = std::str::from_utf8(&out[..length]).expect("the echo is UTF-8");
        assert!(
            text.ends_with(
                "items=[ax2] leaves=[] limit=None extra=none weights=[4,5] slots=[none,sx1]"
            ),
            "{text}"
        );
    }
}
