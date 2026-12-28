//! Rejections that only rustc's type check can make, pinned as stderr snapshots like ffi-macros' own compile-fail suite. These fixtures need core itself, which the ffi-macros suite cannot depend on.

// Host-only: trybuild spawns cargo, which is impossible under emscripten (ENOSYS) and in the iOS Simulator and on Android (no toolchain there).
#[cfg(not(any(target_os = "emscripten", target_os = "ios", target_os = "android")))]
#[test]
fn rejections_are_loud_compile_errors() {
    let cases = trybuild::TestCases::new();
    cases.compile_fail("tests/compile_fail/*.rs");
}
