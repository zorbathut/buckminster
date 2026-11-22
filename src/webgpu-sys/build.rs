//! Links the provisioned wgpu-native shared library, the desktop WebGPU provider. Dynamic because the static archive bundles its own Rust std, which collides with any Rust consumer's (rust_eh_personality).

use std::env;
use std::path::{Path, PathBuf};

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
    // On MSVC the dir holds both wgpu_native.lib (the unusable static) and wgpu_native.dll.lib (the import library); naming the lib "wgpu_native.dll" below selects the latter.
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
    // Read as DEP_WGPU_NATIVE_LIBDIR by dependents' build scripts (rll, host-desktop, ffi-dump) for their rpaths. Cargo doesn't propagate DEP_ metadata transitively, so each lists webgpu-sys directly.
    println!("cargo:libdir={}", lib_dir.display());
    if target_os == "windows" {
        println!("cargo:rustc-link-lib=dylib=wgpu_native.dll");
        // No rpath on windows: loaders need the dll dir on PATH (the tool's test commands arrange this) or the dll beside them (the staging copy below).
    } else {
        println!("cargo:rustc-link-lib=dylib=wgpu_native");
        // For this crate's test binaries under bare cargo. Build-script link args apply only to this package's targets, so the dev-machine path can't leak into a consumer's shipped artifacts.
        println!("cargo:rustc-link-arg=-Wl,-rpath,{}", lib_dir.display());
    }
    stage_shared_library(&lib_dir, &target_os);
}

// Copies the shared library into the profile dir, one stable location for bare cargo runs, the csproj copy, and shipping. Cargo has no profile-dir accessor; the three-level walk-up from OUT_DIR (target/<profile>/build/<crate>-<hash>/out) is a de-facto-stable assumption.
fn stage_shared_library(lib_dir: &Path, target_os: &str) {
    let file = match target_os {
        "windows" => "wgpu_native.dll",
        "macos" => "libwgpu_native.dylib",
        _ => "libwgpu_native.so",
    };
    let source = lib_dir.join(file);
    println!("cargo:rerun-if-changed={}", source.display());
    let out_dir =
        PathBuf::from(env::var_os("OUT_DIR").expect("cargo always sets OUT_DIR for build scripts"));
    let profile_dir = out_dir
        .ancestors()
        .nth(3)
        .expect("OUT_DIR always sits three levels below the profile dir")
        .to_path_buf();
    let dest = profile_dir.join(file);
    let source_bytes = std::fs::read(&source)
        .unwrap_or_else(|error| panic!("cannot read {}: {error}", source.display()));
    // A no-op rerun must not rewrite a library a running process has loaded (a sharing violation on windows), nor churn downstream timestamps.
    if let Ok(dest_bytes) = std::fs::read(&dest)
        && dest_bytes == source_bytes
    {
        return;
    }
    std::fs::write(&dest, source_bytes)
        .unwrap_or_else(|error| panic!("cannot stage {}: {error}", dest.display()));
}

// cfg!(target_os) in a build script reflects the build machine, which is right for locating its cache.
fn default_cache_dir(tag: &str) -> PathBuf {
    // Counterpart: tools/lib/toolchains.py::_cache_root computes the same path, so bare cargo works after any one tool run. The two must not drift.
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
