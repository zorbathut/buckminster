//! Runtime location of the wgpu-native shared library for this crate's outputs. $ORIGIN lets `libbuckminster.so` find `libwgpu_native.so` beside it wherever the csproj copies the pair; the dev-cache rpath covers this crate's test binaries in target/<profile>/deps, where nothing stages the library. The lib dir comes from webgpu-sys's DEP_WGPU_NATIVE_LIBDIR, which needs it as a direct dependency.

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
