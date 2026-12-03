//! Permanent test-only #[buckminster_object] probes: two object kinds that exercise every object-binding arm on every target, wasm included, where the RLL (the production consumer) doesn't run yet. TestObject is a resource (it ends by Destroy, or by its own consume); TestPart is a transient (it ends only by being consumed, by itself or by a TestObject). Their state lives in a demesne state slot, attached on first use. Their C# classes are internal, so they appear in no public API.

use crate::demesne::Demesne;
use crate::ffi::{FfiCode, FfiError, buckminster_export, buckminster_object};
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

pub(crate) struct TestPartCtx;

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
    TestPartCtx,
)> {
    Some((&mut probe_state(d).parts, TestPartCtx))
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
    #[object(create)]
    fn create(_ctx: TestObjectCtx<'_>, start: u64) -> Option<TestObjectEntry> {
        Some(TestObjectEntry {
            value: start,
            limit: None,
            level: LogLevel::Info,
        })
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
    #[object(create)]
    fn create(_ctx: TestPartCtx, value: u32) -> Option<TestPartEntry> {
        Some(TestPartEntry { value })
    }

    /// The part's value.
    #[object(getter)]
    #[expect(unused_variables)]
    fn value(&mut self, part: Rid<handle::TestPart>, ctx: TestPartCtx) -> u32 {
        self.value
    }

    /// Ends the part, returning its value.
    #[object(consume)]
    #[expect(unused_variables)]
    fn seal(self, part: Rid<handle::TestPart>, ctx: TestPartCtx) -> u32 {
        self.value
    }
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
