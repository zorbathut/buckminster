//! Runtime location of the wgpu-native shared library for this crate's linkable outputs. The shipped cdylib gets $ORIGIN so `libbuckminster.so` finds `libwgpu_native.so` beside it wherever the pair is copied (the csproj ships both); the dev-cache rpath additionally covers this crate's own test binaries, which live in target/<profile>/deps where nothing stages the library. The lib dir comes from webgpu-sys's link metadata (DEP_WGPU_NATIVE_LIBDIR -- a direct dependency with a links key; cargo does not propagate DEP_ metadata transitively).

use std::env;

fn main() {
    let target_os = env::var("CARGO_CFG_TARGET_OS")
        .expect("cargo always sets CARGO_CFG_TARGET_OS for build scripts");
    // Windows has no rpath mechanism: the loader searches beside the loading module, which the csproj copy satisfies; test runs get the dll dir on PATH from the tool. (This crate never builds for emscripten.)
    if target_os == "windows" {
        return;
    }
    let libdir = env::var("DEP_WGPU_NATIVE_LIBDIR").expect(
        "webgpu-sys's build script always publishes libdir metadata on non-emscripten targets",
    );
    println!("cargo:rustc-link-arg=-Wl,-rpath,$ORIGIN");
    println!("cargo:rustc-link-arg=-Wl,-rpath,{libdir}");
}
