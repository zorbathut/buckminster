//! Runtime location of the wgpu-native shared library for this crate's dylib, which an app carries it beside. The lib dir, for the crate's own test binaries, comes from webgpu-sys's DEP_WGPU_NATIVE_LIBDIR, which needs it as a direct dependency.

use std::env;

fn main() {
    let target_os = env::var("CARGO_CFG_TARGET_OS")
        .expect("cargo always sets CARGO_CFG_TARGET_OS for build scripts");
    // Windows has no rpath: test runs get the dll dir on PATH from the tool.
    if target_os == "windows" {
        return;
    }
    if target_os == "ios" {
        println!("cargo:rustc-link-arg=-Wl,-rpath,@loader_path");
    }
    let libdir = env::var("DEP_WGPU_NATIVE_LIBDIR").expect(
        "webgpu-sys's build script always publishes libdir metadata on non-emscripten targets",
    );
    println!("cargo:rustc-link-arg=-Wl,-rpath,{libdir}");
}
