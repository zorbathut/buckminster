//! Every rejection path in the buckminster_* macros must stay a loud, instructive compile error; silently widening the vocabulary or degrading a message into trait-bound soup fails these snapshots.

// Host-only: trybuild spawns cargo, which is impossible under emscripten (ENOSYS) and in the iOS Simulator (no toolchain inside), and expansion happens on the host anyway.
#[cfg(not(any(target_os = "emscripten", target_os = "ios")))]
#[test]
fn rejections_are_loud_compile_errors() {
    let cases = trybuild::TestCases::new();
    cases.compile_fail("tests/compile_fail/*.rs");
}
