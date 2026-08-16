//! Links the provisioned wgpu-native shared library, the desktop WebGPU provider. Dynamic on purpose: wgpu-native's static archive is Rust-built and bundles its own std, so linking it into any Rust consumer dies on duplicate runtime symbols (rust_eh_personality) -- the shared library coexists fine across the C ABI.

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
    // Published through the links key as DEP_WGPU_NATIVE_LIBDIR: dependents' build scripts (rll, host-desktop, ffi-dump) read it for their own rpaths instead of re-deriving the cache path. Direct dependents only -- cargo does not propagate DEP_ metadata transitively, which is why those crates each list webgpu-sys as a direct dependency.
    println!("cargo:libdir={}", lib_dir.display());
    if target_os == "windows" {
        println!("cargo:rustc-link-lib=dylib=wgpu_native.dll");
        // No rpath equivalent on windows: binaries that load the dll need its dir on PATH (the tool's test commands arrange this) or the dll beside them (the staging copy below).
    } else {
        println!("cargo:rustc-link-lib=dylib=wgpu_native");
        // The rpath makes this crate's own test binaries runnable under bare cargo. rustc-link-arg from a build script applies only to this package's linkable targets, so this dev-machine path cannot leak into a consumer's shipped artifacts -- those must ship the library next to themselves ($ORIGIN) instead.
        println!("cargo:rustc-link-arg=-Wl,-rpath,{}", lib_dir.display());
    }
    stage_shared_library(&lib_dir, &target_os);
}

// Copies the shared library into the profile dir (target/debug or target/release), giving bare cargo runs, `dotnet build`'s csproj copy, and the shipped-artifact story one stable location. OUT_DIR has no first-class profile-dir accessor; the three-level walk-up (target/<profile>/build/<crate>-<hash>/out) is the de-facto-stable workaround, documented here as the assumption it is.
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
    // Compare-before-write: a no-op rerun must not rewrite a library some running process still has loaded (a sharing violation on windows), nor churn downstream copy timestamps.
    if let Ok(dest_bytes) = std::fs::read(&dest)
        && dest_bytes == source_bytes
    {
        return;
    }
    std::fs::write(&dest, source_bytes)
        .unwrap_or_else(|error| panic!("cannot stage {}: {error}", dest.display()));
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
