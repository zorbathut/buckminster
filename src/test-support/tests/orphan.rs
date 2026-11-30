//! A binary of its own so no parallel test's guard can claim the orphan first. No threads: an orphan is a record from a thread with no guard open, which a dropped guard leaves behind on this one, so the case also runs on the wasm cells.

// Bare #[test] on purpose (allowlisted in tools/lib/conventions.py): the guards are opened by hand around the orphan.
#[test]
#[should_panic(expected = "orphan record")]
fn an_orphan_fails_the_next_guard_to_drop() {
    drop(buckminster_test_support::log_strict());
    log::error!("probe orphan");
    let _next = buckminster_test_support::log_strict();
}
