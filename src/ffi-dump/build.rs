//! Runtime location of the wgpu-native shared library for the dump binary, which links it through rll and runs on every build (build-codegen). The lib dir comes from webgpu-sys's link metadata (DEP_WGPU_NATIVE_LIBDIR -- a direct dependency with a links key; cargo does not propagate DEP_ metadata transitively).

use std::env;

fn main() {
    let target_os = env::var("CARGO_CFG_TARGET_OS")
        .expect("cargo always sets CARGO_CFG_TARGET_OS for build scripts");
    // Windows has no rpath mechanism; the loader finds the dll beside the executable via webgpu-sys's profile-dir staging copy. (This binary never builds for emscripten.)
    if target_os == "windows" {
        return;
    }
    let libdir = env::var("DEP_WGPU_NATIVE_LIBDIR").expect(
        "webgpu-sys's build script always publishes libdir metadata on non-emscripten targets",
    );
    println!("cargo:rustc-link-arg=-Wl,-rpath,{libdir}");
}
