//! Every rejection path in the buckminster_* macros must stay a loud, instructive compile error; silently widening the vocabulary or degrading a message into trait-bound soup fails these snapshots.

// Host-only: trybuild spawns cargo, which is impossible under emscripten (ENOSYS), and expansion happens on the host anyway.
#[cfg(not(target_os = "emscripten"))]
#[test]
fn rejections_are_loud_compile_errors() {
    let cases = trybuild::TestCases::new();
    cases.compile_fail("tests/compile_fail/*.rs");
}
