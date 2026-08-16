//! Links the provisioned wgpu-native shared library, the desktop WebGPU provider. Dynamic on purpose: wgpu-native's static archive is Rust-built and bundles its own std, so linking it into any Rust consumer dies on duplicate runtime symbols (rust_eh_personality) -- the shared library coexists fine across the C ABI.

use std::env;
use std::path::PathBuf;

fn main() {
    // On emscripten the provider is emdawnwebgpu, linked into the .NET wasm publish (M7); there is nothing to resolve or link here.
    let target_os = env::var("CARGO_CFG_TARGET_OS")
        .expect("cargo always sets CARGO_CFG_TARGET_OS for build scripts");
    if target_os == "emscripten" {
        return;
    }

    println!("cargo:rerun-if-env-changed=BUCKMINSTER_WGPU_NATIVE");
    println!("cargo:rerun-if-changed=wgpu-native-version");
    let tag = std::fs::read_to_string(concat!(env!("CARGO_MANIFEST_DIR"), "/wgpu-native-version"))
        .expect("wgpu-native-version must exist next to Cargo.toml (it is the wgpu-native pin)")
        .trim()
        .to_string();
    let artifact_dir = match env::var_os("BUCKMINSTER_WGPU_NATIVE") {
        Some(dir) => PathBuf::from(dir),
        None => default_cache_dir(&tag),
    };

    let lib_dir = artifact_dir.join("lib");
    // On MSVC the archive dir holds both wgpu_native.lib (the unusable static) and wgpu_native.dll.lib (the import library); naming the lib "wgpu_native.dll" below is what makes the linker resolve the latter.
    let lib_file = match target_os.as_str() {
        "windows" => "wgpu_native.dll.lib",
        "macos" => "libwgpu_native.dylib",
        _ => "libwgpu_native.so",
    };
    if !lib_dir.join(lib_file).exists() {
        panic!(
            "wgpu-native not found at {} -- run ./tool.bat build (it fetches wgpu-native {} user-local), or set BUCKMINSTER_WGPU_NATIVE to an extracted release archive from https://github.com/gfx-rs/wgpu-native/releases",
            lib_dir.display(),
            tag
        );
    }

    println!("cargo:rustc-link-search=native={}", lib_dir.display());
    if target_os == "windows" {
        println!("cargo:rustc-link-lib=dylib=wgpu_native.dll");
        // No rpath equivalent on windows: binaries that load the dll need its dir on PATH (the tool's test commands arrange this).
    } else {
        println!("cargo:rustc-link-lib=dylib=wgpu_native");
        // The rpath makes this crate's own test binaries runnable under bare cargo. rustc-link-arg from a build script applies only to this package's linkable targets, so this dev-machine path cannot leak into a consumer's shipped artifacts -- those must ship the library next to themselves ($ORIGIN) instead.
        println!("cargo:rustc-link-arg=-Wl,-rpath,{}", lib_dir.display());
    }
}

// cfg!(target_os) in a build script reflects the machine the build runs on, which is exactly right for locating its cache.
fn default_cache_dir(tag: &str) -> PathBuf {
    // Counterpart: tools/lib/toolchains.py::_cache_root computes this same path in Python -- the duplication is what keeps bare cargo/rust-analyzer working after any one tool run, and the two must not drift.
    let root = if cfg!(target_os = "windows") {
        env::var_os("LOCALAPPDATA")
            .map(PathBuf::from)
            .unwrap_or_else(|| home().join("AppData").join("Local"))
    } else if cfg!(target_os = "macos") {
        home().join("Library").join("Caches")
    } else {
        env::var_os("XDG_CACHE_HOME")
            .map(PathBuf::from)
            .unwrap_or_else(|| home().join(".cache"))
    };
    root.join("buckminster").join("wgpu-native").join(tag)
}

fn home() -> PathBuf {
    let var = if cfg!(target_os = "windows") {
        "USERPROFILE"
    } else {
        "HOME"
    };
    PathBuf::from(env::var_os(var).unwrap_or_else(|| {
        panic!("{var} is not set; cannot locate the user cache dir for the wgpu-native artifact")
    }))
}
