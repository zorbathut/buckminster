//! Runtime location of the wgpu-native shared library for this crate's outputs. $ORIGIN lets `libbuckminster.so` find `libwgpu_native.so` beside it wherever the csproj copies the pair; the dev-cache rpath covers this crate's test binaries in target/<profile>/deps, where nothing stages the library, and an export leaves it out. The lib dir comes from webgpu-sys's DEP_WGPU_NATIVE_LIBDIR, which needs it as a direct dependency.

use std::env;

fn main() {
    let target_os = env::var("CARGO_CFG_TARGET_OS")
        .expect("cargo always sets CARGO_CFG_TARGET_OS for build scripts");
    // Windows has no rpath: the loader searches beside the loading module, which the csproj copy satisfies, and test runs get the dll dir on PATH from the tool.
    if target_os == "windows" {
        return;
    }
    let libdir = env::var("DEP_WGPU_NATIVE_LIBDIR").expect(
        "webgpu-sys's build script always publishes libdir metadata on non-emscripten targets",
    );
    println!("cargo:rustc-link-arg=-Wl,-rpath,$ORIGIN");
    // An export ships the library, so it carries no build-machine path (tools/lib/buildtargets.py export_cargo sets this): the player's loader would search it, and it names the builder's home.
    println!("cargo:rerun-if-env-changed=BUCKMINSTER_EXPORT");
    if env::var_os("BUCKMINSTER_EXPORT").is_none() {
        println!("cargo:rustc-link-arg=-Wl,-rpath,{libdir}");
    }
}
