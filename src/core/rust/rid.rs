//! Generational slotmap RID allocator, behind PLAN.md's "every Rust-side object crossing the FFI boundary is an opaque u64". Instantiated per subsystem, which owns its objects' lifetimes; separate allocators are what make a handle leaking between subsystems detectable.
//!
//! Each instance claims its allocator id from a process-global registry at construction, so crates never coordinate id numbers and an out-of-repo module crate declares allocators without patching core. Ids (24 bits) are never recycled; per-parent child allocators (one per child resource type) are within budget, an allocator per object or per call is not. Deliberately, RID values are stable within a process but not across runs or configurations, because ids depend on which allocators were constructed in what order (in a test binary, test order). Nothing may assume a specific allocator id, golden tests over error or leak-report text included.
//!
//! Ported from Godot's core/templates/rid_owner.h, deviating deliberately: per-slot generations instead of a process-global counter (which wraps program-wide at ~2^31 allocations); a plain Vec of enum slots instead of chunked storage and sentinel encodings (the chunking serves lock-free readers we don't have, and the sentinels collide at generation 0x7FFFFFFF); and an allocator id stored in the RID rather than type safety by convention.

use std::marker::PhantomData;

use crate::ffi::{BuckminsterValidate, BuckminsterWire};
use crate::lock::Mutex;
use crate::lock_class;

/// Bit layout of a RID: low 20 bits slot index, next 20 bits generation, top 24 bits allocator id (high so a small garbage integer decodes to allocator 0, which belongs to nobody). Generation starts at 1 and the raw value 0 is reserved as null, so a live RID is never 0.
///
/// `M` is a marker naming what the handle refers to, never the allocator's stored payload (see buckminster_core::handle). Markers live in each crate's `handle` module.
///
/// ```compile_fail
/// use buckminster_core::rid::RidAllocator;
/// let mut demesnes: RidAllocator<buckminster_core::handle::Demesne, i32> = RidAllocator::new("doc::demesnes");
/// let rid = demesnes.insert(1);
/// let mut others: RidAllocator<i32, i32> = RidAllocator::new("doc::others");
/// // A handle from one allocator does not typecheck against another.
/// others.get(rid);
/// ```
///
/// `#[repr(transparent)]` over the raw u64, so a `Rid<M>` field in a `#[buckminster_struct]` has a u64's layout on the wire and in the C# mirror.
#[repr(transparent)]
pub struct Rid<M> {
    // Every u64 bit pattern must stay a valid Rid: the no-op BuckminsterValidate below relies on it.
    raw: u64,
    // fn(M) -> M rather than M: a function pointer carries the auto-traits unconditionally, so Rid stays Send/Sync/Copy whatever M is, and the form is invariant, the defensive default for an identity marker.
    marker: PhantomData<fn(M) -> M>,
}

const INDEX_BITS: u32 = 20;
const GENERATION_BITS: u32 = 20;
const ALLOCATOR_BITS: u32 = 24;
const GENERATION_SHIFT: u32 = INDEX_BITS;
const ALLOCATOR_SHIFT: u32 = INDEX_BITS + GENERATION_BITS;
const INDEX_MAX: u32 = (1 << INDEX_BITS) - 1;
const GENERATION_MAX: u32 = (1 << GENERATION_BITS) - 1;
const ALLOCATOR_MAX: u32 = (1 << ALLOCATOR_BITS) - 1;

// Hand-written because a derive would bound each impl on M.
impl<M> Clone for Rid<M> {
    fn clone(&self) -> Rid<M> {
        *self
    }
}

impl<M> Copy for Rid<M> {}

impl<M> PartialEq for Rid<M> {
    fn eq(&self, other: &Rid<M>) -> bool {
        self.raw == other.raw
    }
}

impl<M> Eq for Rid<M> {}

impl<M> std::hash::Hash for Rid<M> {
    fn hash<H: std::hash::Hasher>(&self, state: &mut H) {
        self.raw.hash(state);
    }
}

impl<M> std::fmt::Debug for Rid<M> {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "Rid<{}>({:#x})", std::any::type_name::<M>(), self.raw)
    }
}

impl<M> Rid<M> {
    pub const NULL: Rid<M> = Rid {
        raw: 0,
        marker: PhantomData,
    };

    pub fn from_raw(raw: u64) -> Rid<M> {
        Rid {
            raw,
            marker: PhantomData,
        }
    }

    pub fn raw(self) -> u64 {
        self.raw
    }

    pub fn is_null(self) -> bool {
        self.raw == 0
    }

    fn encode(index: u32, allocator: u32, generation: u32) -> Rid<M> {
        debug_assert!(
            index <= INDEX_MAX,
            "index {index} out of the {INDEX_BITS}-bit range"
        );
        debug_assert!(
            allocator <= ALLOCATOR_MAX,
            "allocator id {allocator} out of the {ALLOCATOR_BITS}-bit range"
        );
        debug_assert!(
            (1..=GENERATION_MAX).contains(&generation),
            "generation {generation} out of the {GENERATION_BITS}-bit range"
        );
        Rid::from_raw(
            ((allocator as u64) << ALLOCATOR_SHIFT)
                | ((generation as u64) << GENERATION_SHIFT)
                | index as u64,
        )
    }

    fn index(self) -> u32 {
        (self.raw as u32) & INDEX_MAX
    }

    fn allocator(self) -> u32 {
        (self.raw >> ALLOCATOR_SHIFT) as u32
    }

    fn generation(self) -> u32 {
        (self.raw >> GENERATION_SHIFT) as u32 & GENERATION_MAX
    }
}

unsafe impl<M> BuckminsterWire for Rid<M> {
    #[inline]
    fn buckminster_write_wire(&self, out: &mut [u8]) {
        self.raw.buckminster_write_wire(out)
    }
}

// Any u64 is a representable handle: staleness and allocator mismatch are checked where the handle is used, against the allocator that owns it.
unsafe impl<M> BuckminsterValidate for Rid<M> {
    #[inline]
    unsafe fn buckminster_validate_raw(_ptr: *const Self) -> Result<(), String> {
        Ok(())
    }
}

// Process-global allocator-id assignment. The vec index is the id, so no separate counter can drift from the name list. Slot 0 is seeded None and never claimed, so a zeroed or small garbage handle belongs to nobody. Ids are never recycled (reuse is exactly the aliasing the id exists to reject), so exhaustion is loud rather than wrapping.
//
// Leaf lock: nothing is called while ALLOCATOR_NAMES is held, above all no `log::` macro, since logging is the callback-rule-4 tripwire.
lock_class! { LOCK_ALLOCATOR_NAMES: leaf }
static ALLOCATOR_NAMES: Mutex<Vec<Option<&'static str>>> =
    Mutex::new(&LOCK_ALLOCATOR_NAMES, Vec::new());

// The guard is released before the cap check so an exhaustion panic fires outside the lock; panicking under it would poison ALLOCATOR_NAMES and bury the diagnostic under "mutex poisoned". The cost is one unreachable recorded name on a path that has already panicked.
fn claim_allocator_id(name: &'static str) -> u32 {
    let slot = {
        let mut names = ALLOCATOR_NAMES
            .lock()
            .expect("RID allocator-id registry mutex poisoned: a panic escaped id claiming");
        if names.is_empty() {
            names.push(None);
        }
        names.push(Some(name));
        names.len() - 1
    };
    allocator_slot_to_value(slot, name)
}

// Split out so exhaustion is testable without burning the process-global id space.
fn allocator_slot_to_value(slot: usize, name: &str) -> u32 {
    if slot > ALLOCATOR_MAX as usize {
        panic!(
            "RID allocator id space exhausted claiming an id for {name}: {ALLOCATOR_MAX} allocators can exist per process, and ids are never recycled (a recycled id would let a dead allocator's handles alias a live one's). Per-parent child allocators are within budget; an allocator per object or per call is not. If this is legitimate growth, widen ALLOCATOR_BITS in the RID bit layout."
        );
    }
    slot as u32
}

// Resolved only when a mismatch error is formatted, never on a lookup path; names never change once claimed, so eager resolution gains nothing.
fn allocator_name(id: u32) -> Option<&'static str> {
    let names = ALLOCATOR_NAMES
        .lock()
        .expect("RID allocator-id registry mutex poisoned: a panic escaped id claiming");
    names.get(id as usize).copied().flatten()
}

/// Why a RID operation failed. `remove` failures are errors while `get` failures are `None`: a stale lookup is a normal query the caller decides about, but a stale free is always a caller bug (double-free or cross-subsystem confusion), as in Godot.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RidError {
    Null,
    /// Carries the raw allocator id, not the name: `get`/`get_mut` discard the error, so resolving here would take the registry lock on every failed lookup for nothing. `Display` resolves it.
    WrongAllocator {
        allocator: u32,
    },
    Stale,
    /// One call named the same RID twice where each must be a distinct object (an all-or-none removal).
    Repeated,
}

impl std::fmt::Display for RidError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            RidError::Null => write!(f, "null RID"),
            // The id rides along with the name: child allocators share names, so the name alone could read as a self-mismatch.
            RidError::WrongAllocator { allocator } => match allocator_name(*allocator) {
                Some(owner) => write!(
                    f,
                    "that RID belongs to `{owner}` (allocator {allocator}), not this allocator"
                ),
                None => write!(
                    f,
                    "that RID's allocator id ({allocator}) belongs to no allocator"
                ),
            },
            RidError::Stale => write!(f, "stale RID (already freed, or never allocated here)"),
            RidError::Repeated => write!(f, "the same RID appears twice in one call"),
        }
    }
}

enum Slot<T> {
    // `generation` is the next occupant's stamp, incremented at free time so the free list never holds a retirable slot.
    Free { generation: u32 },
    Occupied { generation: u32, value: T },
    // Generation space exhausted (~1M reuses); never reused, so an ancient stale RID can never alias a new object.
    Retired,
}

/// `M` is the handle marker the minted RIDs carry; `P` is what the allocator stores, free to change without changing what a handle means to C#.
pub struct RidAllocator<M, P> {
    name: &'static str,
    id: u32,
    slots: Vec<Slot<P>>,
    // LIFO free stack: reuse is deterministic given deterministic call order.
    free: Vec<u32>,
    live: usize,
    // Whether the owner took the leak report over (leaks_claim), so Drop prints none.
    leaks_claimed: bool,
    marker: PhantomData<fn(M) -> M>,
}

impl<M, P> RidAllocator<M, P> {
    /// The name is diagnostics-only (leak reports and mismatch errors) and need not be unique; per-parent child allocators sharing a name like "rll::textures" is expected, since each instance gets a distinct allocator id.
    ///
    /// Construction claims an id from a never-recycled process-global space of ~16.7M; per-parent child allocators are within budget, an allocator per object or per call is not.
    pub fn new(name: &'static str) -> RidAllocator<M, P> {
        RidAllocator {
            name,
            id: claim_allocator_id(name),
            slots: Vec::new(),
            free: Vec::new(),
            live: 0,
            leaks_claimed: false,
            marker: PhantomData,
        }
    }

    pub fn insert(&mut self, value: P) -> Rid<M> {
        // `live` increments last because the FFI layer catches panics and keeps allocators alive, so invariants must survive unwinding.
        if let Some(index) = self.free.pop() {
            let Slot::Free { generation } = self.slots[index as usize] else {
                unreachable!("free list pointed at a non-free slot");
            };
            self.slots[index as usize] = Slot::Occupied { generation, value };
            self.live += 1;
            return Rid::encode(index, self.id, generation);
        }
        let index = self.slots.len();
        if index > INDEX_MAX as usize {
            panic!(
                "RidAllocator({}) slot index space exhausted: a RID's index field holds {} slots; widen INDEX_BITS in the RID bit layout if this is legitimate growth",
                self.name,
                INDEX_MAX as usize + 1
            );
        }
        self.slots.push(Slot::Occupied {
            generation: 1,
            value,
        });
        self.live += 1;
        Rid::encode(index as u32, self.id, 1)
    }

    // A stale lookup is a normal query (see RidError), so this is the one sanctioned place the RidError is discarded.
    pub fn get(&self, rid: Rid<M>) -> Option<&P> {
        self.try_get(rid).ok()
    }

    pub fn get_mut(&mut self, rid: Rid<M>) -> Option<&mut P> {
        self.try_get_mut(rid).ok()
    }

    /// Lookup for callers that report why it failed (null / wrong allocator / stale).
    pub fn try_get(&self, rid: Rid<M>) -> Result<&P, RidError> {
        let index = self.resolve(rid)?;
        let Slot::Occupied { value, .. } = &self.slots[index] else {
            unreachable!("resolve returned a non-occupied slot");
        };
        Ok(value)
    }

    pub fn try_get_mut(&mut self, rid: Rid<M>) -> Result<&mut P, RidError> {
        let index = self.resolve(rid)?;
        let Slot::Occupied { value, .. } = &mut self.slots[index] else {
            unreachable!("resolve returned a non-occupied slot");
        };
        Ok(value)
    }

    pub fn remove(&mut self, rid: Rid<M>) -> Result<P, RidError> {
        let index = self.resolve(rid)?;
        let next_generation = rid.generation() + 1;
        let replacement = if next_generation > GENERATION_MAX {
            Slot::Retired
        } else {
            self.free.push(index as u32);
            Slot::Free {
                generation: next_generation,
            }
        };
        let Slot::Occupied { value, .. } = std::mem::replace(&mut self.slots[index], replacement)
        else {
            unreachable!("resolve returned a non-occupied slot");
        };
        self.live -= 1;
        Ok(value)
    }

    /// Removes every handle in `rids` or none of them: each is resolved first, and a stale, foreign or repeated handle fails the whole call with nothing removed, reporting its position. The contract behind a binding's `consumes` parameters, whose wrappers retire only after success.
    pub fn remove_all(&mut self, rids: &[Rid<M>]) -> Result<Vec<P>, (usize, RidError)> {
        for (position, rid) in rids.iter().enumerate() {
            self.resolve(*rid).map_err(|why| (position, why))?;
            if rids[..position]
                .iter()
                .any(|earlier| earlier.raw() == rid.raw())
            {
                return Err((position, RidError::Repeated));
            }
        }
        Ok(rids
            .iter()
            .map(|rid| {
                self.remove(*rid)
                    .expect("every handle resolved above and none repeats")
            })
            .collect())
    }

    pub fn len(&self) -> usize {
        self.live
    }

    pub fn is_empty(&self) -> bool {
        self.live == 0
    }

    /// Every still-live RID, in index order.
    pub fn live(&self) -> Vec<Rid<M>> {
        let mut live = Vec::new();
        for (index, slot) in self.slots.iter().enumerate() {
            if let Slot::Occupied { generation, .. } = slot {
                live.push(Rid::encode(index as u32, self.id, *generation));
            }
        }
        live
    }

    /// The allocator's name and every still-live RID, for an owner that is tearing down and reports what leaked itself: Drop then prints nothing.
    pub fn leaks_claim(&mut self) -> (&'static str, Vec<Rid<M>>) {
        self.leaks_claimed = true;
        (self.name, self.live())
    }

    // Split out of Drop so the report is testable.
    fn leak_report(&self) -> Option<String> {
        if self.leaks_claimed {
            return None;
        }
        let leaked = self.live();
        if leaked.is_empty() {
            return None;
        }
        // Child allocators share names, so the id tells otherwise-identical reports apart.
        Some(format!(
            "RidAllocator({}, allocator {}) dropped with {} live RID(s) leaked: {}",
            self.name,
            self.id,
            leaked.len(),
            leaked
                .iter()
                .map(|rid| format!("{:#x}", rid.raw()))
                .collect::<Vec<_>>()
                .join(", ")
        ))
    }

    // The validity check behind lookup and removal: this allocator's id, and the slot occupied at exactly the RID's generation.
    fn resolve(&self, rid: Rid<M>) -> Result<usize, RidError> {
        if rid.is_null() {
            return Err(RidError::Null);
        }
        if rid.allocator() != self.id {
            return Err(RidError::WrongAllocator {
                allocator: rid.allocator(),
            });
        }
        let index = rid.index() as usize;
        match self.slots.get(index) {
            Some(Slot::Occupied { generation, .. }) if *generation == rid.generation() => Ok(index),
            _ => Err(RidError::Stale),
        }
    }
}

// The leak report of an allocator whose owner doesn't make its own (leaks_claim), raw IDs only. Straight to stderr because this fires during teardown, when the buffered log pipeline may already be gone.
//
// Reads self.name and never ALLOCATOR_NAMES: an allocator can live in a thread_local (host-desktop's window registry does), so this may run while a panic unwinds through ffi::guard, and a lock panic there would be a double panic and an abort.
impl<M, P> Drop for RidAllocator<M, P> {
    fn drop(&mut self) {
        if let Some(report) = self.leak_report() {
            eprintln!("{report}");
        }
    }
}

/// Declares RID handle markers: the ZST plus, in dump builds, the identity the C# emitter names the generated handle type after. Each crate's roster lives in its `handle` module.
///
/// The identity comes from `stringify!` so `NAME` can never disagree with the type it sits on (the same reason `BuckminsterMirror`'s identity is macro-derived).
#[macro_export]
macro_rules! buckminster_handle_markers {
    ($($(#[$attr:meta])* $name:ident),* $(,)?) => {
        $(
            $(#[$attr])*
            pub struct $name;

            #[cfg(feature = "ffi-dump")]
            impl $crate::ffi::meta::BuckminsterHandle for $name {
                const CRATE: &'static str = ::core::env!("CARGO_PKG_NAME");
                const NAME: &'static str = ::core::stringify!($name);
            }
        )*
    };
}

#[cfg(test)]
mod tests {
    use super::*;

    // Never constructed. Static marker separation is pinned by the compile_fail doctest on Rid; these tests cover the runtime allocator id, which defends the FFI boundary where the marker is erased.
    struct MarkerA;

    // No assertion hardcodes an id value: the whole binary shares the id space and tests run in parallel.

    #[buckminster_test_support::test]
    fn insert_get_roundtrip() {
        let mut allocator: RidAllocator<MarkerA, &str> =
            RidAllocator::new("test::insert_get_roundtrip");
        let rid = allocator.insert("hello");
        assert!(!rid.is_null());
        assert_eq!(allocator.get(rid), Some(&"hello"));
        assert_eq!(allocator.len(), 1);
        assert_eq!(rid.index(), 0);
        assert_eq!(rid.generation(), 1);
    }

    #[buckminster_test_support::test]
    fn remove_all_removes_everything_or_nothing() {
        let mut allocator: RidAllocator<MarkerA, u32> =
            RidAllocator::new("test::remove_all_removes_everything_or_nothing");
        let a = allocator.insert(1);
        let b = allocator.insert(2);
        let c = allocator.insert(3);
        allocator.remove(b).expect("b is live");
        let (position, why) = allocator
            .remove_all(&[a, b, c])
            .expect_err("a stale handle in the middle must fail the whole call");
        assert_eq!((position, why), (1, RidError::Stale));
        let (position, why) = allocator
            .remove_all(&[a, c, a])
            .expect_err("a repeated handle must fail the whole call");
        assert_eq!((position, why), (2, RidError::Repeated));
        assert_eq!(allocator.len(), 2, "failed calls must remove nothing");
        assert_eq!(allocator.remove_all(&[c, a]), Ok(vec![3, 1]));
        assert!(allocator.is_empty());
    }

    // Pins the field widths and offsets. The literal raw value is the load-bearing assertion: encode and the getters would agree with themselves under any layout.
    #[buckminster_test_support::test]
    fn bit_layout_roundtrip() {
        let rid = Rid::<MarkerA>::encode(5, 200, 3);
        assert_eq!(rid.raw(), 0x0000_C800_0030_0005);
        assert_eq!(rid.index(), 5);
        assert_eq!(rid.allocator(), 200);
        assert_eq!(rid.generation(), 3);
        assert_eq!(Rid::from_raw(rid.raw()), rid);
    }

    // All-ceilings tiles the full 64 bits, catching a field bleeding into its neighbor through the explicit masks.
    #[buckminster_test_support::test]
    fn ceiling_values_roundtrip_without_field_bleed() {
        let rid = Rid::<MarkerA>::encode(INDEX_MAX, ALLOCATOR_MAX, GENERATION_MAX);
        assert_eq!(rid.raw(), u64::MAX);
        assert_eq!(rid.index(), INDEX_MAX);
        assert_eq!(rid.allocator(), ALLOCATOR_MAX);
        assert_eq!(rid.generation(), GENERATION_MAX);
    }

    #[buckminster_test_support::test]
    fn get_mut_mutates() {
        let mut allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::get_mut_mutates");
        let rid = allocator.insert(10);
        *allocator.get_mut(rid).unwrap() += 5;
        assert_eq!(allocator.get(rid), Some(&15));
    }

    #[buckminster_test_support::test]
    fn remove_returns_value_and_stales_the_rid() {
        let mut allocator: RidAllocator<MarkerA, i32> =
            RidAllocator::new("test::remove_returns_value");
        let rid = allocator.insert(42);
        assert_eq!(allocator.remove(rid), Ok(42));
        assert_eq!(allocator.get(rid), None);
        assert_eq!(allocator.len(), 0);
    }

    #[buckminster_test_support::test]
    fn reuse_gets_new_generation_and_stale_rid_never_aliases() {
        let mut allocator: RidAllocator<MarkerA, &str> =
            RidAllocator::new("test::reuse_gets_new_generation");
        let old = allocator.insert("old");
        allocator.remove(old).unwrap();
        let new = allocator.insert("new");
        assert_eq!(new.index(), old.index());
        assert_ne!(new.generation(), old.generation());
        assert_eq!(allocator.get(old), None);
        assert_eq!(allocator.get(new), Some(&"new"));
    }

    #[buckminster_test_support::test]
    fn double_free_is_a_loud_error() {
        let mut allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::double_free");
        let rid = allocator.insert(1);
        allocator.remove(rid).unwrap();
        assert_eq!(allocator.remove(rid), Err(RidError::Stale));
    }

    // Same payload type in both: ids are per instance, so the two are still distinguishable (e.g. two demesnes' same-typed children).
    #[buckminster_test_support::test]
    fn allocator_mismatch_rejected() {
        let mut apples: RidAllocator<MarkerA, i32> = RidAllocator::new("test::apples");
        let mut oranges: RidAllocator<MarkerA, i32> = RidAllocator::new("test::oranges");
        assert_ne!(apples.id, oranges.id);
        let apple = apples.insert(1);
        let orange = oranges.insert(2);
        // Same index and generation; only the allocator id differs.
        assert_eq!(orange.index(), apple.index());
        assert_eq!(orange.generation(), apple.generation());
        assert_eq!(oranges.get(apple), None);
        assert_eq!(apples.get(orange), None);
        assert!(matches!(
            oranges.remove(apple),
            Err(RidError::WrongAllocator { .. })
        ));
    }

    #[buckminster_test_support::test]
    fn allocator_mismatch_error_names_the_minting_allocator_and_its_id() {
        let mut windows: RidAllocator<MarkerA, i32> = RidAllocator::new("test::windows");
        let mut demesnes: RidAllocator<MarkerA, i32> = RidAllocator::new("test::demesnes");
        let window = windows.insert(1);
        let why = demesnes.remove(window).unwrap_err();
        assert_eq!(
            why,
            RidError::WrongAllocator {
                allocator: windows.id
            }
        );
        // Same-named allocators are told apart by nothing else.
        assert!(why.to_string().contains("test::windows"));
        assert!(
            why.to_string()
                .contains(&format!("(allocator {})", windows.id))
        );
    }

    // Id 0 is never claimed, so a zeroed or small garbage handle reports as garbage rather than as some subsystem's.
    #[buckminster_test_support::test]
    fn unclaimed_allocator_id_reports_as_belonging_to_no_allocator() {
        let mut allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::unclaimed_id");
        assert_ne!(allocator.id, 0);
        let garbage = Rid::<MarkerA>::encode(0, 0, 1);
        let why = allocator.remove(garbage).unwrap_err();
        assert_eq!(why, RidError::WrongAllocator { allocator: 0 });
        assert!(why.to_string().contains("belongs to no allocator"));
    }

    #[buckminster_test_support::test]
    fn allocator_name_resolves_owners_and_rejects_the_unclaimed() {
        let allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::allocator_name");
        assert_eq!(allocator_name(allocator.id), Some("test::allocator_name"));
        assert_eq!(allocator_name(0), None);
    }

    // The name is a label, not an identity.
    #[buckminster_test_support::test]
    fn duplicate_names_still_get_distinct_ids() {
        let first: RidAllocator<MarkerA, i32> = RidAllocator::new("test::same_name");
        let second: RidAllocator<MarkerA, i32> = RidAllocator::new("test::same_name");
        assert_ne!(first.id, second.id);
    }

    // Generated object wrappers report why a resolve failed, so all three reasons must come through.
    #[buckminster_test_support::test]
    fn try_get_reports_the_reason() {
        let mut allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::try_get");
        assert_eq!(allocator.try_get(Rid::NULL).err(), Some(RidError::Null));
        let rid = allocator.insert(7);
        assert_eq!(allocator.try_get(rid), Ok(&7));
        *allocator.try_get_mut(rid).unwrap() += 1;
        assert_eq!(allocator.try_get(rid), Ok(&8));
        let mut other: RidAllocator<MarkerA, i32> = RidAllocator::new("test::try_get_other");
        assert_eq!(
            other.try_get_mut(rid).err(),
            Some(RidError::WrongAllocator {
                allocator: allocator.id
            })
        );
        allocator.remove(rid).unwrap();
        assert_eq!(allocator.try_get(rid).err(), Some(RidError::Stale));
    }

    // Allocators are built from whatever thread reaches them first, so the claim must be thread-safe.
    //
    // Wherever std can start threads: thread::spawn fails on single-threaded emscripten, which cannot race this claim anyway.
    #[cfg(any(not(target_os = "emscripten"), target_feature = "atomics"))]
    #[buckminster_test_support::test]
    fn concurrent_claims_are_all_distinct() {
        let claimed: Vec<u32> = std::thread::scope(|scope| {
            let handles: Vec<_> = (0..8)
                .map(|_| {
                    scope.spawn(|| {
                        let allocator: RidAllocator<MarkerA, i32> =
                            RidAllocator::new("test::concurrent");
                        allocator.id
                    })
                })
                .collect();
            handles
                .into_iter()
                .map(|handle| handle.join().expect("claim thread panicked"))
                .collect()
        });
        let distinct: std::collections::HashSet<u32> = claimed.iter().copied().collect();
        assert_eq!(distinct.len(), claimed.len());
    }

    #[buckminster_test_support::test]
    fn allocator_slot_at_the_ceiling_is_valid() {
        assert_eq!(
            allocator_slot_to_value(ALLOCATOR_MAX as usize, "test::ceiling"),
            ALLOCATOR_MAX
        );
    }

    #[buckminster_test_support::test]
    #[should_panic(expected = "id space exhausted")]
    fn allocator_id_space_exhaustion_is_loud() {
        allocator_slot_to_value(ALLOCATOR_MAX as usize + 1, "test::one_too_many");
    }

    #[buckminster_test_support::test]
    fn null_rid_rejected() {
        let mut allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::null_rid");
        assert_eq!(allocator.get(Rid::NULL), None);
        assert_eq!(allocator.remove(Rid::NULL), Err(RidError::Null));
    }

    #[buckminster_test_support::test]
    fn out_of_range_index_is_stale_not_panic() {
        let mut allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::out_of_range");
        let bogus = Rid::encode(999, allocator.id, 1);
        assert_eq!(allocator.get(bogus), None);
        assert_eq!(allocator.remove(bogus), Err(RidError::Stale));
    }

    #[buckminster_test_support::test]
    fn free_list_is_lifo_and_order_pinned() {
        let mut allocator: RidAllocator<MarkerA, &str> = RidAllocator::new("test::free_list_lifo");
        let a = allocator.insert("a");
        let b = allocator.insert("b");
        let c = allocator.insert("c");
        assert_eq!((a.index(), b.index(), c.index()), (0, 1, 2));
        allocator.remove(a).unwrap();
        allocator.remove(c).unwrap();
        // Freed 0 then 2, so LIFO hands back 2 then 0. This order is part of the determinism contract: changing it is a breaking determinism event, not a refactor detail.
        let first = allocator.insert("first");
        let second = allocator.insert("second");
        assert_eq!(first.index(), 2);
        assert_eq!(second.index(), 0);
        let third = allocator.insert("third");
        assert_eq!(third.index(), 3);
    }

    #[buckminster_test_support::test]
    fn generation_exhaustion_retires_the_slot() {
        let mut allocator: RidAllocator<MarkerA, &str> =
            RidAllocator::new("test::generation_exhaustion");
        let rid = allocator.insert("about to retire");
        // Age the slot to the last usable generation instead of cycling it.
        allocator.slots[0] = Slot::Occupied {
            generation: GENERATION_MAX,
            value: "about to retire",
        };
        let aged = Rid::encode(0, allocator.id, GENERATION_MAX);
        assert_eq!(allocator.get(aged), Some(&"about to retire"));
        assert_eq!(allocator.get(rid), None);
        allocator.remove(aged).unwrap();
        // The retire branch skips the free-list push; it must still keep the live count right.
        assert_eq!(allocator.len(), 0);
        // Retired, not freed: the next insert uses a fresh index and the aged RID stays dead.
        let next = allocator.insert("fresh");
        assert_eq!(next.index(), 1);
        assert_eq!(allocator.len(), 1);
        assert_eq!(allocator.get(aged), None);
        assert_eq!(allocator.remove(aged), Err(RidError::Stale));
    }

    #[buckminster_test_support::test]
    fn leaks_lists_live_rids_in_index_order() {
        let mut allocator: RidAllocator<MarkerA, &str> =
            RidAllocator::new("test::leaks_in_index_order");
        let a = allocator.insert("a");
        let b = allocator.insert("b");
        let c = allocator.insert("c");
        allocator.remove(b).unwrap();
        assert_eq!(allocator.live(), vec![a, c]);
        allocator.remove(a).unwrap();
        allocator.remove(c).unwrap();
        assert_eq!(allocator.live(), Vec::new());
    }

    #[buckminster_test_support::test]
    fn leak_report_names_the_allocator() {
        let mut allocator: RidAllocator<MarkerA, &str> = RidAllocator::new("test::leak_report");
        assert_eq!(allocator.leak_report(), None);
        let rid = allocator.insert("leaked");
        let report = allocator.leak_report().expect("one live RID is a leak");
        assert!(report.contains("test::leak_report"));
        assert!(report.contains(&format!("{:#x}", rid.raw())));
        // Drain it so dropping this allocator prints no leak report.
        allocator.remove(rid).unwrap();
    }

    #[buckminster_test_support::test]
    fn claimed_leaks_are_the_owners_to_report() {
        let mut allocator: RidAllocator<MarkerA, &str> = RidAllocator::new("test::claimed");
        let rid = allocator.insert("leaked");
        assert_eq!(allocator.leaks_claim(), ("test::claimed", vec![rid]));
        assert_eq!(allocator.leak_report(), None);
    }

    #[buckminster_test_support::test]
    fn raw_roundtrip_is_the_ffi_contract() {
        let mut allocator: RidAllocator<MarkerA, &str> = RidAllocator::new("test::raw_roundtrip");
        let rid = allocator.insert("crossing");
        assert_eq!(Rid::from_raw(rid.raw()), rid);
        assert_eq!(allocator.get(Rid::from_raw(rid.raw())), Some(&"crossing"));
        assert_eq!(Rid::<MarkerA>::NULL.raw(), 0);
    }

    #[buckminster_test_support::test]
    fn rid_is_layout_identical_to_u64() {
        assert_eq!(
            std::mem::size_of::<Rid<MarkerA>>(),
            std::mem::size_of::<u64>()
        );
        assert_eq!(
            std::mem::align_of::<Rid<MarkerA>>(),
            std::mem::align_of::<u64>()
        );
    }

    #[buckminster_test_support::test]
    fn rid_writes_its_raw_value_to_the_wire() {
        let rid = Rid::<MarkerA>::from_raw(0x0123_4567_89ab_cdef);
        let mut out = [0u8; 8];
        rid.buckminster_write_wire(&mut out);
        assert_eq!(out, 0x0123_4567_89ab_cdef_u64.to_ne_bytes());
    }

    #[buckminster_test_support::test]
    fn every_raw_value_validates() {
        for raw in [0u64, 1, 0x0123_4567_89ab_cdef, u64::MAX] {
            let ptr = std::ptr::from_ref(&raw).cast::<Rid<MarkerA>>();
            assert_eq!(
                unsafe { Rid::buckminster_validate_raw(ptr) },
                Ok(()),
                "{raw:#x}"
            );
        }
    }
}
