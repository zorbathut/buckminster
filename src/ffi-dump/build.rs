//! Rpath to the wgpu-native shared library for the dump binary, which links it through rll and runs on every build (build-codegen). The lib dir comes from webgpu-sys's DEP_WGPU_NATIVE_LIBDIR (see Cargo.toml for why it is a direct dependency).

use std::env;

fn main() {
    let target_os = env::var("CARGO_CFG_TARGET_OS")
        .expect("cargo always sets CARGO_CFG_TARGET_OS for build scripts");
    // Windows has no rpath; the loader finds the dll beside the executable, where build-codegen stages it before running this binary (tools/lib/buildtargets.py). This binary never builds for emscripten.
    if target_os == "windows" {
        return;
    }
    let libdir = env::var("DEP_WGPU_NATIVE_LIBDIR").expect(
        "webgpu-sys's build script always publishes libdir metadata on non-emscripten targets",
    );
    println!("cargo:rustc-link-arg=-Wl,-rpath,{libdir}");
}
