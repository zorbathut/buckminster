//! The engine's locks: `Mutex` and `RwLock` over std's, each built with a `LockClass` that places it in a declared lock order. Under `debug_assertions` every acquisition is checked, before it blocks, against the locks its thread already holds, and one the order doesn't allow is reported and panics, whether or not it would have deadlocked on that run. A build without debug_assertions keeps the API and skips the check; none of the tool's builds is one, since every cargo profile keeps the engine's own debug-assertions (src/Cargo.toml).
//!
//! The order: a class names the classes it may be taken under (`under`), from its own crate or an upstream one, so the order is a DAG by construction: a cycle within a crate is a cycle between constants, which doesn't compile, and a crate can't name a downstream crate's classes. The check allows a lock under another when the held class is reachable through `under`, transitively. A **leaf** class (`leaf`) may be taken under any class that isn't a leaf and holds nothing, not even a `log::` call: logging's locks and the RID allocator-name registry. No two locks of one class are held at once, which is what keeps a body from locking a second value of its own registry.
//!
//! What this can't see: locks inside C libraries and C#, `OnceLock`/`Once` initialization, and waits on threads or channels. A violation involving a leaf is reported to stderr alone, so where a C callback's `catch_unwind` swallows its panic nothing fails. The clippy ban on std's locks (src/clippy.toml) lints native targets only, so web-only code escapes it. See ARCHITECTURE.md "Threading model".

#![expect(
    clippy::disallowed_types,
    reason = "the wrappers over std's locks, which everything else uses instead"
)]

use std::fmt;
use std::ops::{Deref, DerefMut};
use std::panic::Location;
use std::sync::{LockResult, PoisonError};

/// A kind of lock and its place in the lock order. Declared with [`lock_class!`], never built by hand.
pub struct LockClass {
    // module_path!()::NAME: the identity, since a const has no address of its own.
    name: &'static str,
    #[cfg_attr(
        not(debug_assertions),
        expect(dead_code, reason = "read by the debug-only check")
    )]
    leaf: bool,
    under: &'static [LockClass],
}

impl LockClass {
    #[doc(hidden)]
    pub const fn declare(name: &'static str, leaf: bool, under: &'static [LockClass]) -> LockClass {
        LockClass { name, leaf, under }
    }

    /// The class's path, as violations name it.
    pub fn name(&self) -> &'static str {
        self.name
    }

    // Whether `outer` is among the classes this one is declared directly under, for checks made while declaring (RootRegistry::new).
    pub const fn is_declared_under(&self, outer: &LockClass) -> bool {
        let mut index = 0;
        while index < self.under.len() {
            if str_eq(self.under[index].name, outer.name) {
                return true;
            }
            index += 1;
        }
        false
    }

    #[cfg(debug_assertions)]
    fn is(&self, other: &LockClass) -> bool {
        self.name == other.name
    }

    // Whether this class may be taken while `held` is held: held is somewhere up its `under` chain.
    #[cfg(debug_assertions)]
    fn may_be_taken_under(&self, held: &LockClass) -> bool {
        self.under
            .iter()
            .any(|outer| outer.is(held) || outer.may_be_taken_under(held))
    }
}

const fn str_eq(left: &str, right: &str) -> bool {
    let (left, right) = (left.as_bytes(), right.as_bytes());
    if left.len() != right.len() {
        return false;
    }
    let mut index = 0;
    while index < left.len() {
        if left[index] != right[index] {
            return false;
        }
        index += 1;
    }
    true
}

impl fmt::Debug for LockClass {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        formatter.write_str(self.name)
    }
}

/// Declares a lock class as a `const`: `lock_class! { pub NAME }` (taken under nothing), `lock_class! { pub NAME: under [OUTER, other_crate::OUTER2] }`, or `lock_class! { pub NAME: leaf }`. Classes under it name it in their own `under`.
#[macro_export]
macro_rules! lock_class {
    ($(#[$meta:meta])* $vis:vis $name:ident) => {
        $(#[$meta])* $vis const $name: $crate::lock::LockClass = $crate::lock::LockClass::declare(concat!(module_path!(), "::", stringify!($name)), false, &[]);
    };
    ($(#[$meta:meta])* $vis:vis $name:ident: leaf) => {
        $(#[$meta])* $vis const $name: $crate::lock::LockClass = $crate::lock::LockClass::declare(concat!(module_path!(), "::", stringify!($name)), true, &[]);
    };
    ($(#[$meta:meta])* $vis:vis $name:ident: under [$($outer:path),+ $(,)?]) => {
        $(#[$meta])* $vis const $name: $crate::lock::LockClass = $crate::lock::LockClass::declare(concat!(module_path!(), "::", stringify!($name)), false, &[$($outer),+]);
    };
}

/// Panics, after reporting, if this thread holds any engine lock: for code about to call out (into C#, under callback rule 4) where holding one could deadlock against a call back in.
#[track_caller]
pub fn assert_none_held(site: &str) {
    #[cfg(debug_assertions)]
    held::assert_none(site, Location::caller());
    #[cfg(not(debug_assertions))]
    let _ = site;
}

/// [`std::sync::Mutex`] with a lock class, checked on every acquisition in debug builds.
pub struct Mutex<T> {
    class: &'static LockClass,
    inner: std::sync::Mutex<T>,
}

impl<T> Mutex<T> {
    pub const fn new(class: &'static LockClass, value: T) -> Mutex<T> {
        Mutex {
            class,
            inner: std::sync::Mutex::new(value),
        }
    }

    /// As [`std::sync::Mutex::lock`], after checking the lock order.
    #[track_caller]
    pub fn lock(&self) -> LockResult<MutexGuard<'_, T>> {
        let entry = Entry::acquire(self.class, Location::caller());
        match self.inner.lock() {
            Ok(inner) => Ok(MutexGuard { inner, entry }),
            Err(poisoned) => Err(PoisonError::new(MutexGuard {
                inner: poisoned.into_inner(),
                entry,
            })),
        }
    }

    pub fn into_inner(self) -> LockResult<T> {
        self.inner.into_inner()
    }

    pub fn get_mut(&mut self) -> LockResult<&mut T> {
        self.inner.get_mut()
    }
}

/// [`std::sync::RwLock`] with a lock class, checked on every acquisition in debug builds. A read counts as holding the class, as a write does: a second read of one class on one thread can deadlock behind a queued writer.
pub struct RwLock<T> {
    class: &'static LockClass,
    inner: std::sync::RwLock<T>,
}

impl<T> RwLock<T> {
    pub const fn new(class: &'static LockClass, value: T) -> RwLock<T> {
        RwLock {
            class,
            inner: std::sync::RwLock::new(value),
        }
    }

    /// As [`std::sync::RwLock::read`], after checking the lock order.
    #[track_caller]
    pub fn read(&self) -> LockResult<RwLockReadGuard<'_, T>> {
        let entry = Entry::acquire(self.class, Location::caller());
        match self.inner.read() {
            Ok(inner) => Ok(RwLockReadGuard { inner, entry }),
            Err(poisoned) => Err(PoisonError::new(RwLockReadGuard {
                inner: poisoned.into_inner(),
                entry,
            })),
        }
    }

    /// As [`std::sync::RwLock::write`], after checking the lock order.
    #[track_caller]
    pub fn write(&self) -> LockResult<RwLockWriteGuard<'_, T>> {
        let entry = Entry::acquire(self.class, Location::caller());
        match self.inner.write() {
            Ok(inner) => Ok(RwLockWriteGuard { inner, entry }),
            Err(poisoned) => Err(PoisonError::new(RwLockWriteGuard {
                inner: poisoned.into_inner(),
                entry,
            })),
        }
    }

    pub fn into_inner(self) -> LockResult<T> {
        self.inner.into_inner()
    }

    pub fn get_mut(&mut self) -> LockResult<&mut T> {
        self.inner.get_mut()
    }
}

// A held lock's record on its thread, removed when its guard drops. Declared after the std guard in each guard, but whether the record or the lock goes first doesn't matter: the record is this thread's alone.
struct Entry {
    #[cfg(debug_assertions)]
    class: &'static LockClass,
}

impl Entry {
    #[cfg_attr(not(debug_assertions), expect(unused_variables))]
    fn acquire(class: &'static LockClass, at: &'static Location<'static>) -> Entry {
        #[cfg(debug_assertions)]
        {
            held::acquire(class, at);
            Entry { class }
        }
        #[cfg(not(debug_assertions))]
        Entry {}
    }
}

impl Drop for Entry {
    fn drop(&mut self) {
        #[cfg(debug_assertions)]
        held::release(self.class);
    }
}

/// A [`Mutex`]'s guard.
pub struct MutexGuard<'a, T> {
    inner: std::sync::MutexGuard<'a, T>,
    #[expect(dead_code, reason = "held for its Drop")]
    entry: Entry,
}

/// A [`RwLock`]'s shared guard.
pub struct RwLockReadGuard<'a, T> {
    inner: std::sync::RwLockReadGuard<'a, T>,
    #[expect(dead_code, reason = "held for its Drop")]
    entry: Entry,
}

/// A [`RwLock`]'s exclusive guard.
pub struct RwLockWriteGuard<'a, T> {
    inner: std::sync::RwLockWriteGuard<'a, T>,
    #[expect(dead_code, reason = "held for its Drop")]
    entry: Entry,
}

impl<T> Deref for MutexGuard<'_, T> {
    type Target = T;
    fn deref(&self) -> &T {
        &self.inner
    }
}

impl<T> DerefMut for MutexGuard<'_, T> {
    fn deref_mut(&mut self) -> &mut T {
        &mut self.inner
    }
}

impl<T> Deref for RwLockReadGuard<'_, T> {
    type Target = T;
    fn deref(&self) -> &T {
        &self.inner
    }
}

impl<T> Deref for RwLockWriteGuard<'_, T> {
    type Target = T;
    fn deref(&self) -> &T {
        &self.inner
    }
}

impl<T> DerefMut for RwLockWriteGuard<'_, T> {
    fn deref_mut(&mut self) -> &mut T {
        &mut self.inner
    }
}

// As std's: the value, or a lock's poisoned/locked state.
impl<T: fmt::Debug> fmt::Debug for Mutex<T> {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.inner.fmt(formatter)
    }
}

impl<T: fmt::Debug> fmt::Debug for RwLock<T> {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.inner.fmt(formatter)
    }
}

impl<T: fmt::Debug> fmt::Debug for MutexGuard<'_, T> {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.inner.fmt(formatter)
    }
}

impl<T: fmt::Debug> fmt::Debug for RwLockReadGuard<'_, T> {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.inner.fmt(formatter)
    }
}

impl<T: fmt::Debug> fmt::Debug for RwLockWriteGuard<'_, T> {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.inner.fmt(formatter)
    }
}

// The locks this thread holds and the check against them. Per thread because the order is a property of one thread's nesting; another thread's locks matter only through the deadlock the order rules out.
#[cfg(debug_assertions)]
mod held {
    use std::cell::Cell;
    use std::fmt::Write;
    use std::panic::Location;

    use super::LockClass;

    // Deeper than any nesting the engine has; a deeper one is reported as a bug rather than grown into.
    const DEPTH: usize = 8;

    type Held = Option<(&'static LockClass, &'static Location<'static>)>;

    thread_local! {
        // Const-initialized with no Drop, so a lock taken from a thread-local's destructor (a proxy released at thread exit) still finds it.
        static HELD: Cell<[Held; DEPTH]> = const { Cell::new([None; DEPTH]) };
    }

    pub(super) fn acquire(class: &'static LockClass, at: &'static Location<'static>) {
        let mut held = HELD.get();
        // Mid-unwind the check is skipped, since a second panic aborts; the record is still kept, so the guard's drop finds it.
        if !std::thread::panicking() {
            check(&held, class, at);
        }
        match held.iter_mut().find(|slot| slot.is_none()) {
            Some(slot) => *slot = Some((class, at)),
            None => {
                if !std::thread::panicking() {
                    violation(
                        &held,
                        &format!(
                            "taking {} at {at} would hold more than {DEPTH} engine locks at once on this thread",
                            class.name
                        ),
                        class.leaf,
                    );
                }
                // Mid-unwind a lock past the depth goes unrecorded, and release finds nothing to remove.
                return;
            }
        }
        HELD.set(held);
    }

    pub(super) fn release(class: &'static LockClass) {
        let mut held = HELD.get();
        // The latest record of the class: one class is held twice only when its check was skipped mid-unwind.
        match held
            .iter_mut()
            .rev()
            .find(|slot| slot.is_some_and(|(recorded, _)| recorded.is(class)))
        {
            Some(slot) => *slot = None,
            // A lock taken mid-unwind past the depth went unrecorded.
            None if std::thread::panicking() => {}
            None => panic!(
                "{} released with no record of it on this thread: the lock checker lost track (a forgotten guard leaves a stale record instead)",
                class.name
            ),
        }
        HELD.set(held);
    }

    pub(super) fn assert_none(site: &str, at: &'static Location<'static>) {
        let held = HELD.get();
        // Mid-unwind (a proxy dropped while a body unwinds under a lock) a second panic would abort, as in acquire.
        if held.iter().all(Option::is_none) || std::thread::panicking() {
            return;
        }
        violation(
            &held,
            &format!(
                "{site} at {at} runs with engine locks held, which must never be held across a call out"
            ),
            false,
        );
    }

    fn check(held: &[Held; DEPTH], class: &'static LockClass, at: &'static Location<'static>) {
        for (holding, _) in held.iter().flatten() {
            let why = if holding.is(class) {
                "a second lock of a class this thread already holds".to_string()
            } else if holding.leaf {
                format!("{} is a leaf, under which nothing is taken", holding.name)
            } else if !class.leaf && !class.may_be_taken_under(holding) {
                format!("{} isn't declared under {}", class.name, holding.name)
            } else {
                continue;
            };
            violation(
                held,
                &format!("lock order violation: taking {} at {at}: {why}", class.name),
                class.leaf,
            );
        }
    }

    // Reports, then panics with the same text. The report goes to the log, where tests fail on it even if the panic is swallowed (a C callback's catch_unwind), unless a leaf is involved, which logging could re-enter; then to stderr alone.
    fn violation(held: &[Held; DEPTH], what: &str, taking_leaf: bool) -> ! {
        let mut message = what.to_string();
        message.push_str("; this thread holds:");
        for (class, at) in held.iter().flatten() {
            write!(message, " {} (taken at {at})", class.name)
                .expect("writing to a String can't fail");
        }
        let involves_leaf = taking_leaf || held.iter().flatten().any(|(class, _)| class.leaf);
        if involves_leaf {
            eprintln!("[buckminster_core::lock] {message}");
        } else {
            log::error!(target: "buckminster_core::lock", "{message}");
        }
        panic!("{message}");
    }
}

crate::lock_class! { LOCK_TEST_FIRST }
crate::lock_class! { LOCK_TEST_SECOND }

/// Permanent test-only export: takes two locks in an order nothing declares, so the C# suite proves the lock order is checked in each build it runs against (debug ones; a release build returns Ok).
#[crate::ffi::buckminster_export]
fn lock_test_violate() -> Result<(), crate::ffi::FfiError> {
    let first = Mutex::new(&LOCK_TEST_FIRST, ());
    let second = Mutex::new(&LOCK_TEST_SECOND, ());
    let _first = first.lock().expect("a fresh lock");
    let _second = second.lock().expect("a fresh lock");
    Ok(())
}

// The checker's state is per thread, and every test ends holding nothing, so these share the test thread wherever libtest puts them, single-threaded emscripten included.
#[cfg(test)]
#[cfg(debug_assertions)]
mod tests {
    use std::panic::{AssertUnwindSafe, catch_unwind};

    use super::*;

    crate::lock_class! { LOCK_TEST_OUTER }
    crate::lock_class! { LOCK_TEST_MIDDLE: under [LOCK_TEST_OUTER] }
    crate::lock_class! { LOCK_TEST_INNER: under [LOCK_TEST_MIDDLE] }
    crate::lock_class! { LOCK_TEST_UNRELATED }
    crate::lock_class! { LOCK_TEST_LEAF: leaf }
    crate::lock_class! { LOCK_TEST_LEAF_OTHER: leaf }

    // The panic's text, for a body that must panic.
    fn panic_text(body: impl FnOnce()) -> String {
        let payload = catch_unwind(AssertUnwindSafe(body)).expect_err("the body must panic");
        match payload.downcast::<String>() {
            Ok(text) => *text,
            Err(payload) => payload
                .downcast::<&str>()
                .map(|text| text.to_string())
                .expect("a text panic"),
        }
    }

    fn is_lock_report(record: &buckminster_test_support::Record) -> bool {
        record.target == "buckminster_core::lock"
    }

    #[buckminster_test_support::test]
    fn declared_orders_pass_directly_and_transitively() {
        let outer = Mutex::new(&LOCK_TEST_OUTER, ());
        let middle = Mutex::new(&LOCK_TEST_MIDDLE, ());
        let inner = RwLock::new(&LOCK_TEST_INNER, ());
        let leaf = Mutex::new(&LOCK_TEST_LEAF, ());
        {
            let _outer = outer.lock().unwrap();
            let _middle = middle.lock().unwrap();
            let _inner = inner.write().unwrap();
            let _leaf = leaf.lock().unwrap();
        }
        let _outer = outer.lock().unwrap();
        let _inner = inner
            .read()
            .expect("inner is declared under outer through middle");
    }

    #[buckminster_test_support::test]
    fn an_undeclared_order_is_reported_and_panics_naming_both_locks() {
        log.expect(log::Level::Error, is_lock_report);
        log.expect(log::Level::Error, is_lock_report);
        let outer = Mutex::new(&LOCK_TEST_OUTER, ());
        let middle = Mutex::new(&LOCK_TEST_MIDDLE, ());
        let unrelated = Mutex::new(&LOCK_TEST_UNRELATED, ());
        let reversed = panic_text(|| {
            let _middle = middle.lock().unwrap();
            let _outer = outer.lock().unwrap();
        });
        assert!(
            reversed.contains(LOCK_TEST_OUTER.name()) && reversed.contains(LOCK_TEST_MIDDLE.name()),
            "{reversed}"
        );
        assert!(
            reversed.contains(file!()),
            "names where each was taken: {reversed}"
        );
        let undeclared = panic_text(|| {
            let _outer = outer.lock().unwrap();
            let _unrelated = unrelated.lock().unwrap();
        });
        assert!(
            undeclared.contains(LOCK_TEST_UNRELATED.name()),
            "{undeclared}"
        );
        assert_none_held("after the violations unwound");
    }

    // The check runs before blocking: relocking one std mutex on its own thread would deadlock instead.
    #[buckminster_test_support::test]
    fn a_second_lock_of_a_held_class_panics_before_blocking() {
        log.expect(log::Level::Error, is_lock_report);
        log.expect(log::Level::Error, is_lock_report);
        // Each case poisons the lock it held, so each takes its own.
        let relocked = Mutex::new(&LOCK_TEST_UNRELATED, ());
        panic_text(|| {
            let _first = relocked.lock().unwrap();
            let _again = relocked.lock().unwrap();
        });
        let first = Mutex::new(&LOCK_TEST_UNRELATED, ());
        let second = Mutex::new(&LOCK_TEST_UNRELATED, ());
        panic_text(|| {
            let _first = first.lock().unwrap();
            let _second = second.lock().unwrap();
        });
    }

    #[buckminster_test_support::test]
    fn a_read_under_a_read_of_one_class_panics() {
        log.expect(log::Level::Error, is_lock_report);
        let shared = RwLock::new(&LOCK_TEST_UNRELATED, ());
        panic_text(|| {
            let _first = shared.read().unwrap();
            let _second = shared.read().unwrap();
        });
    }

    // A violation that involves a leaf goes to stderr alone, since logging takes leaves: the strict logger would fail this test on a record.
    #[buckminster_test_support::test]
    fn nothing_is_taken_under_a_leaf() {
        let leaf = Mutex::new(&LOCK_TEST_LEAF, ());
        let other = Mutex::new(&LOCK_TEST_LEAF_OTHER, ());
        let outer = Mutex::new(&LOCK_TEST_OUTER, ());
        let under_leaf = panic_text(|| {
            let _leaf = leaf.lock().unwrap();
            let _other = other.lock().unwrap();
        });
        assert!(under_leaf.contains(LOCK_TEST_LEAF.name()), "{under_leaf}");
        panic_text(|| {
            let _leaf = leaf.lock().unwrap();
            let _outer = outer.lock().unwrap();
        });
    }

    #[buckminster_test_support::test]
    fn locks_release_in_any_order() {
        let outer = Mutex::new(&LOCK_TEST_OUTER, ());
        let middle = Mutex::new(&LOCK_TEST_MIDDLE, ());
        let inner = Mutex::new(&LOCK_TEST_INNER, ());
        let outer_guard = outer.lock().unwrap();
        let middle_guard = middle.lock().unwrap();
        drop(outer_guard);
        let inner_guard = inner.lock().expect("still under middle");
        drop(middle_guard);
        drop(inner_guard);
        assert_none_held("after every guard dropped");
        let _outer = outer.lock().expect("outer is free again");
    }

    #[buckminster_test_support::test]
    fn a_panic_under_a_lock_releases_it_and_poisons_it() {
        let outer = Mutex::new(&LOCK_TEST_OUTER, 7);
        panic_text(|| {
            let _outer = outer.lock().unwrap();
            panic!("a body panics");
        });
        assert_none_held("after the panic unwound");
        let poisoned = outer.lock().expect_err("the panic poisoned it");
        assert_eq!(
            *poisoned.into_inner(),
            7,
            "the poisoned guard still reads the value"
        );
        assert_none_held("after the poisoned guard dropped");
    }

    extern "C" fn demo_invoke(_userdata: u64, value: i32, out_value: *mut i32) -> i32 {
        // SAFETY: the generated caller passes its own out-local.
        unsafe { *out_value = value };
        0
    }

    extern "C" fn demo_release(_userdata: u64) -> i32 {
        0
    }

    fn demo_vtable() -> crate::CallbackDemoVtable {
        crate::CallbackDemoVtable {
            userdata: 0,
            invoke: demo_invoke,
            release: demo_release,
        }
    }

    // Callback rule 4 as the generated code checks it: every call into C#, and every release, from any #[buckminster_trait].
    #[buckminster_test_support::test]
    fn generated_callback_calls_refuse_a_held_lock() {
        use crate::CallbackDemo;
        log.expect(log::Level::Error, is_lock_report);
        log.expect(log::Level::Error, is_lock_report);
        let mut vtable = demo_vtable();
        assert!(
            vtable.invoke(3).is_ok_and(|value| value == 3),
            "nothing held, so the call goes through"
        );
        drop(crate::CallbackDemoProxy::from_vtable(demo_vtable()));
        let outer = Mutex::new(&LOCK_TEST_OUTER, ());
        let invoked = panic_text(|| {
            let _outer = outer.lock().unwrap();
            let returned = demo_vtable().invoke(3);
            unreachable!("the call panics before returning: {}", returned.is_ok());
        });
        assert!(invoked.contains("CallbackDemo::invoke"), "{invoked}");
        let outer = Mutex::new(&LOCK_TEST_OUTER, ());
        let released = panic_text(|| {
            let proxy = crate::CallbackDemoProxy::from_vtable(demo_vtable());
            let _outer = outer.lock().unwrap();
            drop(proxy);
        });
        assert!(released.contains("CallbackDemo release"), "{released}");
    }

    #[buckminster_test_support::test]
    fn calling_out_with_a_lock_held_is_reported() {
        log.expect(log::Level::Error, is_lock_report);
        assert_none_held("with nothing held");
        let outer = Mutex::new(&LOCK_TEST_OUTER, ());
        let text = panic_text(|| {
            let _outer = outer.lock().unwrap();
            assert_none_held("a test call out");
        });
        assert!(
            text.contains("a test call out") && text.contains(LOCK_TEST_OUTER.name()),
            "{text}"
        );
    }
}
