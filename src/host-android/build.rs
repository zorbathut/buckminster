//! What the library an app carries links beyond its crates, and, for the crate's own test binaries on a desktop, where wgpu-native is, which comes from webgpu-sys's DEP_WGPU_NATIVE_LIBDIR and so needs it as a direct dependency.

use std::env;

fn main() {
    let target_os = env::var("CARGO_CFG_TARGET_OS")
        .expect("cargo always sets CARGO_CFG_TARGET_OS for build scripts");
    if target_os == "android" {
        // The system log's, which ndk-sys declares and doesn't link.
        println!("cargo:rustc-link-lib=log");
        return;
    }
    // Windows has no rpath: test runs get the dll dir on PATH from the tool.
    if target_os == "windows" {
        return;
    }
    let libdir = env::var("DEP_WGPU_NATIVE_LIBDIR").expect(
        "webgpu-sys's build script always publishes libdir metadata on non-emscripten targets",
    );
    println!("cargo:rustc-link-arg=-Wl,-rpath,{libdir}");
}
