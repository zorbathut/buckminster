//! Generational slotmap RID allocator -- the one shared implementation behind PLAN.md's "every Rust-side object crossing the FFI boundary is an opaque u64". Instantiated per subsystem: a subsystem owns the lifetimes of the objects it allocates, and separate allocators are what make a handle leaking from one subsystem into another detectable at all.
//!
//! Each instance claims its allocator id from a process-global registry at construction, so no crate coordinates id numbers with any other and a module crate outside this repo declares an allocator without patching core. Ids are plentiful (24 bits) and per-parent child allocators are the sanctioned pattern -- a parent's state carrying one allocator per child resource type -- but ids are never recycled, so the claim registry's name list grows monotonically (~16 bytes per construction; the id cap binds long before the memory does). What the budget does not fund is an allocator per object or per call. The consequence, and it is deliberate: RID values are stable within a process but not across runs or configurations, because id values depend on which allocators were constructed and in what order -- which in a test binary means test order. Nothing may assume a specific allocator id, golden tests over error or leak-report text included.
//!
//! Ported from Godot's core/templates/rid_owner.h with deliberate deviations: per-slot generations instead of Godot's process-global counter (whose stale detection wraps program-wide at ~2^31 allocations), a plain Vec of enum slots instead of chunked storage + sentinel-value validator encodings (the chunking exists for Godot's lock-free readers, which we don't have; the sentinels collide at generation 0x7FFFFFFF), and an allocator id actually stored in the RID (Godot's type safety is purely which-owner-you-ask, by convention).

use std::marker::PhantomData;
use std::sync::Mutex;

/// Bit layout of a RID: low 20 bits slot index, next 20 bits generation, top 24 bits allocator id (high so a small garbage integer decodes to allocator 0, which belongs to nobody). Generation starts at 1 and the raw value 0 is reserved as null, so a live RID is never 0.
///
/// `M` is a marker naming what the handle refers to, never the allocator's stored payload -- storage is an implementation detail free to change, while the handle's identity is exactly what must not. Markers live in each crate's `handle` module.
///
/// ```compile_fail
/// use buckminster_core::rid::RidAllocator;
/// let mut demesnes: RidAllocator<buckminster_core::handle::Demesne, i32> = RidAllocator::new("doc::demesnes");
/// let rid = demesnes.insert(1);
/// let mut others: RidAllocator<i32, i32> = RidAllocator::new("doc::others");
/// // A handle from one allocator does not typecheck against another.
/// others.get(rid);
/// ```
pub struct Rid<M> {
    raw: u64,
    // fn(M) -> M rather than M: a function-pointer type carries the auto-traits unconditionally, so Rid stays Send/Sync/Copy no matter what M is, and the fn(M) -> M form is invariant -- the defensive default for a pure identity marker.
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

// Hand-written rather than derived: a derive would bound each impl on M, and a marker is never required to be Clone/Eq/Hash itself.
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

// Process-global allocator-id assignment. The vec index IS the id, so there is no separate counter that could drift from the name list. Slot 0 is seeded None and never claimed: it keeps a zeroed or small-integer garbage handle attributable to nobody, and keeps allocator_name's None branch meaningful. Ids are never recycled -- handing a dead allocator's id to a live one is exactly the aliasing the id exists to reject -- so the space is consumed monotonically and exhaustion is loud rather than wrapping.
//
// Leaf lock. Nothing is called while ALLOCATOR_NAMES is held -- no `log::` macro above all, since the log path is the callback-rule-4 tripwire the demesne and platform lock-discipline comments exist for.
static ALLOCATOR_NAMES: Mutex<Vec<Option<&'static str>>> = Mutex::new(Vec::new());

// The guard is released before the cap check, so an exhaustion panic fires outside the lock. Checking first would panic while holding it, poisoning ALLOCATOR_NAMES and replacing the exhaustion diagnostic with "mutex poisoned" on every construction after the first failure. The cost of this order is a recorded name at an index no id can reach, on a path that has already panicked.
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

// Split out from claim_allocator_id so exhaustion is testable without burning the process-global id space.
fn allocator_slot_to_value(slot: usize, name: &str) -> u32 {
    if slot > ALLOCATOR_MAX as usize {
        panic!(
            "RID allocator id space exhausted claiming an id for {name}: {ALLOCATOR_MAX} allocators can exist per process, and ids are never recycled (a recycled id would let a dead allocator's handles alias a live one's). Per-parent child allocators are within budget; an allocator per object or per call is not. If this is legitimate growth, widen ALLOCATOR_BITS in the RID bit layout."
        );
    }
    slot as u32
}

// The name of the allocator owning this id. Resolved only when a mismatch error is formatted, never on a lookup path -- ids are never recycled, so a name is immutable once claimed and there is nothing to gain by resolving eagerly.
fn allocator_name(id: u32) -> Option<&'static str> {
    let names = ALLOCATOR_NAMES
        .lock()
        .expect("RID allocator-id registry mutex poisoned: a panic escaped id claiming");
    names.get(id as usize).copied().flatten()
}

/// Why `remove` failures are loud errors while `get` failures are `None`: a stale lookup is a normal query the caller decides about, but a stale free is always a caller bug (double-free or cross-subsystem confusion) -- mirroring Godot's null-on-stale-lookup vs ERR_FAIL-on-stale-free split.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RidError {
    Null,
    /// Carries the raw allocator id rather than the owning allocator's name: `get`/`get_mut` discard the error entirely, so resolving the name here would take the registry's lock on every failed lookup and throw the answer away. `Display` resolves it.
    WrongAllocator {
        allocator: u32,
    },
    Stale,
}

impl std::fmt::Display for RidError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            RidError::Null => write!(f, "null RID"),
            // The id rides along with the name: per-parent child allocators share names ("rll::textures" many times over), so the name alone would read as a nonsense self-mismatch.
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
        }
    }
}

enum Slot<T> {
    // `generation` in Free is the value the next occupant will be stamped with (incremented at free time, not reuse time, so the free list never holds a retirable slot).
    Free { generation: u32 },
    Occupied { generation: u32, value: T },
    // A slot whose 20-bit generation space is exhausted; never reused, so an ancient stale RID can never alias a new object. ~1M reuses per slot before this triggers.
    Retired,
}

/// `M` is the handle marker the minted RIDs carry; `P` is what the allocator actually stores. Splitting them lets storage change (boxing, interior mutability) without changing what a handle means to C#.
pub struct RidAllocator<M, P> {
    name: &'static str,
    id: u32,
    slots: Vec<Slot<P>>,
    // LIFO free stack -- deterministic given deterministic call order, per the Determinism rules (nothing randomizes reuse).
    free: Vec<u32>,
    live: usize,
    marker: PhantomData<fn(M) -> M>,
}

impl<M, P> RidAllocator<M, P> {
    /// The name is diagnostics-only: it identifies this allocator in its leak report, and in the mismatch errors other allocators raise against handles it minted. Names need not be unique -- two instances always get distinct allocator ids regardless, and per-parent child allocators sharing a name like "rll::textures" is the expected shape (the id tells them apart).
    ///
    /// Construction claims an allocator id from a process-global space of ~16.7M that is never recycled; per-parent child allocators are within budget, an allocator per object or per call is not.
    pub fn new(name: &'static str) -> RidAllocator<M, P> {
        RidAllocator {
            name,
            id: claim_allocator_id(name),
            slots: Vec::new(),
            free: Vec::new(),
            live: 0,
            marker: PhantomData,
        }
    }

    pub fn insert(&mut self, value: P) -> Rid<M> {
        // `live` increments at the end of each path, not up front: this crate's FFI layer catches panics and keeps allocators alive afterward, so invariants must survive unwinding.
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

    // The Option adapters over try_get/try_get_mut: a stale lookup is a normal query the caller decides about (the doc on RidError), so this is the one sanctioned place the RidError is discarded.
    pub fn get(&self, rid: Rid<M>) -> Option<&P> {
        self.try_get(rid).ok()
    }

    pub fn get_mut(&mut self, rid: Rid<M>) -> Option<&mut P> {
        self.try_get_mut(rid).ok()
    }

    /// The Result-bearing lookup for callers that report the reason: Ok, or exactly why not (null / wrong allocator / stale).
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

    pub fn len(&self) -> usize {
        self.live
    }

    pub fn is_empty(&self) -> bool {
        self.live == 0
    }

    // Every still-live RID, in index order. The shutdown leak report; also usable by future engine-destroy assertions.
    pub fn leaks(&self) -> Vec<Rid<M>> {
        let mut leaked = Vec::new();
        for (index, slot) in self.slots.iter().enumerate() {
            if let Slot::Occupied { generation, .. } = slot {
                leaked.push(Rid::encode(index as u32, self.id, *generation));
            }
        }
        leaked
    }

    // Split out of Drop so the report is observable: a diagnostic that only ever fires from a destructor is otherwise untestable.
    fn leak_report(&self) -> Option<String> {
        let leaked = self.leaks();
        if leaked.is_empty() {
            return None;
        }
        // The allocator id rides along for the same reason mismatch errors carry it: per-parent child allocators share names, and two demesnes' otherwise-identical reports must be tellable apart.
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

    // The one validity check behind both lookup and removal: Ok(index into slots) only when the RID carries this allocator's id and the slot is occupied at exactly the RID's generation.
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

// Shutdown leak report, Godot's "%d RID allocations were leaked at exit" in spirit: raw IDs only for now, richer attribution (allocation sites) later. Straight to stderr because this fires during teardown -- the buffered log pipeline may already be gone, and a leak report that can itself be leaked is no report at all.
//
// The report reads self.name and never consults ALLOCATOR_NAMES, for a harder reason than convenience: an allocator can live in a thread_local (host-desktop's window registry does), so this runs during thread teardown, possibly while a panic is already unwinding through ffi::guard. A lock panic there would be a double panic -- an abort, taking the FFI's whole panic-containment story with it.
impl<M, P> Drop for RidAllocator<M, P> {
    fn drop(&mut self) {
        if let Some(report) = self.leak_report() {
            eprintln!("{report}");
        }
    }
}

/// Declares RID handle markers: the ZST plus, in dump builds, the identity the C# emitter names the generated handle type after. Each crate's roster lives in its `handle` module.
///
/// The identity comes from `stringify!` rather than a hand-written string on purpose. A marker's whole job is to be an identity, so a `NAME` that could silently disagree with the type it sits on would be the one drift this system cannot tolerate -- and it is the same reason `BuckminsterMirror`'s identity is macro-derived rather than authored.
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

    // A marker exists only to give the tests a handle identity; it is never constructed. Static separation of two markers is pinned by the compile_fail doctest on Rid, not here -- these tests are about the runtime allocator id, which is what defends the FFI boundary where the marker is erased to a u64.
    struct MarkerA;

    // Allocator ids are claimed from a process-global registry, so no assertion below hardcodes an id value: the whole binary shares the space and tests run in parallel. The bit layout is pinned separately by bit_layout_roundtrip, which needs no allocator at all.

    #[test]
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

    // The one place the three fields' widths and offsets are pinned, using distinct values per field. The literal raw value is the load-bearing assertion: the accessors alone would agree with themselves under any layout, since encode and the getters move together.
    #[test]
    fn bit_layout_roundtrip() {
        let rid = Rid::<MarkerA>::encode(5, 200, 3);
        assert_eq!(rid.raw(), 0x0000_C800_0030_0005);
        assert_eq!(rid.index(), 5);
        assert_eq!(rid.allocator(), 200);
        assert_eq!(rid.generation(), 3);
        assert_eq!(Rid::from_raw(rid.raw()), rid);
    }

    // Index and generation both lean on explicit masks (neither field ends at a natural cast boundary); all-ceilings tiles the full 64 bits exactly, which is what catches a field bleeding into its neighbor.
    #[test]
    fn ceiling_values_roundtrip_without_field_bleed() {
        let rid = Rid::<MarkerA>::encode(INDEX_MAX, ALLOCATOR_MAX, GENERATION_MAX);
        assert_eq!(rid.raw(), u64::MAX);
        assert_eq!(rid.index(), INDEX_MAX);
        assert_eq!(rid.allocator(), ALLOCATOR_MAX);
        assert_eq!(rid.generation(), GENERATION_MAX);
    }

    #[test]
    fn get_mut_mutates() {
        let mut allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::get_mut_mutates");
        let rid = allocator.insert(10);
        *allocator.get_mut(rid).unwrap() += 5;
        assert_eq!(allocator.get(rid), Some(&15));
    }

    #[test]
    fn remove_returns_value_and_stales_the_rid() {
        let mut allocator: RidAllocator<MarkerA, i32> =
            RidAllocator::new("test::remove_returns_value");
        let rid = allocator.insert(42);
        assert_eq!(allocator.remove(rid), Ok(42));
        assert_eq!(allocator.get(rid), None);
        assert_eq!(allocator.len(), 0);
    }

    #[test]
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

    #[test]
    fn double_free_is_a_loud_error() {
        let mut allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::double_free");
        let rid = allocator.insert(1);
        allocator.remove(rid).unwrap();
        assert_eq!(allocator.remove(rid), Err(RidError::Stale));
    }

    // Both allocators hold i32: ids are claimed per instance, so two allocators over the SAME payload type are still distinguishable -- the sim-side/render-side case, and the two-demesnes-same-child-type case.
    #[test]
    fn allocator_mismatch_rejected() {
        let mut apples: RidAllocator<MarkerA, i32> = RidAllocator::new("test::apples");
        let mut oranges: RidAllocator<MarkerA, i32> = RidAllocator::new("test::oranges");
        assert_ne!(apples.id, oranges.id);
        let apple = apples.insert(1);
        let orange = oranges.insert(2);
        // Same index and generation in both; only the allocator id differs -- the exact confusion the id exists to reject.
        assert_eq!(orange.index(), apple.index());
        assert_eq!(orange.generation(), apple.generation());
        assert_eq!(oranges.get(apple), None);
        assert_eq!(apples.get(orange), None);
        assert!(matches!(
            oranges.remove(apple),
            Err(RidError::WrongAllocator { .. })
        ));
    }

    #[test]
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
        // The id must ride along with the name: same-named allocators (per-parent children) are told apart by nothing else.
        assert!(why.to_string().contains("test::windows"));
        assert!(
            why.to_string()
                .contains(&format!("(allocator {})", windows.id))
        );
    }

    // Id 0 is seeded and never claimed, so it is the one id guaranteed to belong to nobody. A zeroed or small-integer garbage handle therefore reports as garbage rather than as some subsystem's.
    #[test]
    fn unclaimed_allocator_id_reports_as_belonging_to_no_allocator() {
        let mut allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::unclaimed_id");
        assert_ne!(allocator.id, 0);
        let garbage = Rid::<MarkerA>::encode(0, 0, 1);
        let why = allocator.remove(garbage).unwrap_err();
        assert_eq!(why, RidError::WrongAllocator { allocator: 0 });
        assert!(why.to_string().contains("belongs to no allocator"));
    }

    #[test]
    fn allocator_name_resolves_owners_and_rejects_the_unclaimed() {
        let allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::allocator_name");
        assert_eq!(allocator_name(allocator.id), Some("test::allocator_name"));
        assert_eq!(allocator_name(0), None);
    }

    // The name is a diagnostic label, not an identity: new() promises two instances get distinct ids no matter what they are called.
    #[test]
    fn duplicate_names_still_get_distinct_ids() {
        let first: RidAllocator<MarkerA, i32> = RidAllocator::new("test::same_name");
        let second: RidAllocator<MarkerA, i32> = RidAllocator::new("test::same_name");
        assert_ne!(first.id, second.id);
    }

    // The reason-bearing lookups behind get/get_mut: generated object wrappers report exactly why a resolve failed, so all three reasons must come through.
    #[test]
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

    // The claim is what the process-global registry exists to make safe, and allocators are built from whatever thread reaches them first.
    //
    // Native-only: the emscripten cells are single-threaded, so thread::spawn fails there outright. Nothing is lost -- a single-threaded target cannot race this claim.
    #[cfg(not(target_os = "emscripten"))]
    #[test]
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

    #[test]
    fn allocator_slot_at_the_ceiling_is_valid() {
        assert_eq!(
            allocator_slot_to_value(ALLOCATOR_MAX as usize, "test::ceiling"),
            ALLOCATOR_MAX
        );
    }

    #[test]
    #[should_panic(expected = "id space exhausted")]
    fn allocator_id_space_exhaustion_is_loud() {
        allocator_slot_to_value(ALLOCATOR_MAX as usize + 1, "test::one_too_many");
    }

    #[test]
    fn null_rid_rejected() {
        let mut allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::null_rid");
        assert_eq!(allocator.get(Rid::NULL), None);
        assert_eq!(allocator.remove(Rid::NULL), Err(RidError::Null));
    }

    #[test]
    fn out_of_range_index_is_stale_not_panic() {
        let mut allocator: RidAllocator<MarkerA, i32> = RidAllocator::new("test::out_of_range");
        let bogus = Rid::encode(999, allocator.id, 1);
        assert_eq!(allocator.get(bogus), None);
        assert_eq!(allocator.remove(bogus), Err(RidError::Stale));
    }

    #[test]
    fn free_list_is_lifo_and_order_pinned() {
        let mut allocator: RidAllocator<MarkerA, &str> = RidAllocator::new("test::free_list_lifo");
        let a = allocator.insert("a");
        let b = allocator.insert("b");
        let c = allocator.insert("c");
        assert_eq!((a.index(), b.index(), c.index()), (0, 1, 2));
        allocator.remove(a).unwrap();
        allocator.remove(c).unwrap();
        // Freed 0 then 2; LIFO reuse must hand back 2 first, then 0. This exact order is part of the determinism contract -- if it changes, that is a breaking determinism event, not a refactor detail.
        let first = allocator.insert("first");
        let second = allocator.insert("second");
        assert_eq!(first.index(), 2);
        assert_eq!(second.index(), 0);
        let third = allocator.insert("third");
        assert_eq!(third.index(), 3);
    }

    #[test]
    fn generation_exhaustion_retires_the_slot() {
        let mut allocator: RidAllocator<MarkerA, &str> =
            RidAllocator::new("test::generation_exhaustion");
        let rid = allocator.insert("about to retire");
        // In-module test surgery: age the slot to the last usable generation instead of cycling it 16M times.
        allocator.slots[0] = Slot::Occupied {
            generation: GENERATION_MAX,
            value: "about to retire",
        };
        let aged = Rid::encode(0, allocator.id, GENERATION_MAX);
        assert_eq!(allocator.get(aged), Some(&"about to retire"));
        assert_eq!(allocator.get(rid), None);
        allocator.remove(aged).unwrap();
        // The retire branch is the one remove path that skips the free-list push -- pin that it still keeps the live count right.
        assert_eq!(allocator.len(), 0);
        // The slot is retired, not freed: the next insert must use a fresh index, and the aged RID stays dead forever.
        let next = allocator.insert("fresh");
        assert_eq!(next.index(), 1);
        assert_eq!(allocator.len(), 1);
        assert_eq!(allocator.get(aged), None);
        assert_eq!(allocator.remove(aged), Err(RidError::Stale));
    }

    #[test]
    fn leaks_lists_live_rids_in_index_order() {
        let mut allocator: RidAllocator<MarkerA, &str> =
            RidAllocator::new("test::leaks_in_index_order");
        let a = allocator.insert("a");
        let b = allocator.insert("b");
        let c = allocator.insert("c");
        allocator.remove(b).unwrap();
        assert_eq!(allocator.leaks(), vec![a, c]);
        allocator.remove(a).unwrap();
        allocator.remove(c).unwrap();
        assert_eq!(allocator.leaks(), Vec::new());
    }

    #[test]
    fn leak_report_names_the_allocator() {
        let mut allocator: RidAllocator<MarkerA, &str> = RidAllocator::new("test::leak_report");
        assert_eq!(allocator.leak_report(), None);
        let rid = allocator.insert("leaked");
        let report = allocator.leak_report().expect("one live RID is a leak");
        assert!(report.contains("test::leak_report"));
        assert!(report.contains(&format!("{:#x}", rid.raw())));
        // Drain it so dropping this allocator does not print a leak report the test deliberately provoked.
        allocator.remove(rid).unwrap();
    }

    #[test]
    fn raw_roundtrip_is_the_ffi_contract() {
        let mut allocator: RidAllocator<MarkerA, &str> = RidAllocator::new("test::raw_roundtrip");
        let rid = allocator.insert("crossing");
        assert_eq!(Rid::from_raw(rid.raw()), rid);
        assert_eq!(allocator.get(Rid::from_raw(rid.raw())), Some(&"crossing"));
        assert_eq!(Rid::<MarkerA>::NULL.raw(), 0);
    }
}
