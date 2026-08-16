//! Runtime location of the wgpu-native shared library for this crate's own test binaries. The lib dir comes from webgpu-sys's link metadata (DEP_WGPU_NATIVE_LIBDIR, available because webgpu-sys is a direct dependency with a links key), so the cache-path knowledge stays in that one build script.

use std::env;

fn main() {
    let target_os = env::var("CARGO_CFG_TARGET_OS")
        .expect("cargo always sets CARGO_CFG_TARGET_OS for build scripts");
    // Emscripten: the provider is emdawnwebgpu at M7, nothing to locate. Windows: no rpath mechanism; test runs get the dll dir on PATH from the tool, and shipped consumers load it from beside themselves.
    if target_os == "emscripten" || target_os == "windows" {
        return;
    }
    let libdir = env::var("DEP_WGPU_NATIVE_LIBDIR").expect(
        "webgpu-sys's build script always publishes libdir metadata on non-emscripten targets",
    );
    println!("cargo:rustc-link-arg=-Wl,-rpath,{libdir}");
}
