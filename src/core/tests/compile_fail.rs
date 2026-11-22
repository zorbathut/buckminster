//! Rejections that only rustc's type check can make, pinned as stderr snapshots like ffi-macros' own compile-fail suite. These fixtures need core itself, which the ffi-macros suite cannot depend on.

// Host-only: trybuild spawns cargo, which is impossible under emscripten (ENOSYS).
#[cfg(not(target_os = "emscripten"))]
#[test]
fn rejections_are_loud_compile_errors() {
    let cases = trybuild::TestCases::new();
    cases.compile_fail("tests/compile_fail/*.rs");
}
