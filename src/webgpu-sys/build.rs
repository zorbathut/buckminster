//! Links the provisioned wgpu-native shared library, the native WebGPU provider. Dynamic because the static archive bundles its own Rust std, which collides with any Rust consumer's (rust_eh_personality).

use std::env;
use std::path::{Path, PathBuf};

fn main() {
    // On emscripten the provider is emdawnwebgpu, linked into the .NET wasm publish (M7); there is nothing to resolve or link here.
    let target_os = env::var("CARGO_CFG_TARGET_OS")
        .expect("cargo always sets CARGO_CFG_TARGET_OS for build scripts");
    if target_os == "emscripten" {
        return;
    }

    // Only a Mac links for iOS. Elsewhere a build for it is a lint (tools/check.py), which needs no library, and the directory its dependents' build scripts ask for is never read.
    if target_os == "ios" && !cfg!(target_os = "macos") {
        println!("cargo:libdir=");
        return;
    }

    println!("cargo:rerun-if-env-changed=BUCKMINSTER_WGPU_NATIVE");
    println!("cargo:rerun-if-changed=wgpu-native-version");
    // Read when the script runs; env! would keep the dir it was compiled in, which a moved checkout leaves behind.
    let manifest_dir = PathBuf::from(
        env::var_os("CARGO_MANIFEST_DIR")
            .expect("cargo always sets CARGO_MANIFEST_DIR for build scripts"),
    );
    let tag = std::fs::read_to_string(manifest_dir.join("wgpu-native-version"))
        .expect("wgpu-native-version must exist next to Cargo.toml (it is the wgpu-native pin)")
        .trim()
        .to_string();
    // On MSVC the dir holds both wgpu_native.lib (the unusable static) and wgpu_native.dll.lib (the import library); naming the lib "wgpu_native.dll" below selects the latter.
    let lib_file = match target_os.as_str() {
        "windows" => "wgpu_native.dll.lib",
        "macos" | "ios" => "libwgpu_native.dylib",
        _ => "libwgpu_native.so",
    };
    // Android's builds are artifacts of their own, one per processor, which the tool provisions for whoever builds for Android. Elsewhere a build for it is a lint (tools/check.py), as for iOS above: without one this names nothing, and a link says what it lacks.
    if target_os == "android" {
        let name = format!(
            "{ARTIFACT_NAME_ANDROID}-{}",
            env::var("CARGO_CFG_TARGET_ARCH")
                .expect("cargo always sets CARGO_CFG_TARGET_ARCH for build scripts")
        );
        let lib_dirs = artifact_dirs(&manifest_dir, &name, &tag).map(|dir| dir.join("lib"));
        for dir in &lib_dirs {
            // The missing too, or one installed later would go unseen.
            println!("cargo:rerun-if-changed={}", dir.join(lib_file).display());
        }
        println!("cargo:rustc-link-lib=dylib=wgpu_native");
        match lib_dirs.iter().find(|dir| dir.join(lib_file).exists()) {
            Some(dir) => {
                println!("cargo:rustc-link-search=native={}", dir.display());
                println!("cargo:libdir={}", dir.display());
            }
            None => println!("cargo:libdir="),
        }
        return;
    }
    // The simulator's build is an artifact of its own, and the override names a build for the host, which it can't stand in for.
    let (artifact_name, override_dir) = if target_os == "ios" {
        assert_eq!(
            env::var("CARGO_CFG_TARGET_ABI").as_deref(),
            Ok("sim"),
            "wgpu-native is provisioned for the iOS Simulator only, not for devices"
        );
        (ARTIFACT_NAME_IOS_SIMULATOR, None)
    } else {
        (ARTIFACT_NAME, env::var_os("BUCKMINSTER_WGPU_NATIVE"))
    };
    // The tool's probe order (tools/lib/toolchains.py, provision.py): the override, then the checkout's .tools/ (in a worktree, a link to the main checkout's), then the user cache. The first holding the library wins.
    let candidates: Vec<PathBuf> = match override_dir {
        Some(dir) => vec![PathBuf::from(dir)],
        None => artifact_dirs(&manifest_dir, artifact_name, &tag).to_vec(),
    };
    let Some(artifact_dir) = candidates
        .iter()
        .find(|dir| dir.join("lib").join(lib_file).exists())
    else {
        let tried: Vec<String> = candidates
            .iter()
            .map(|dir| dir.display().to_string())
            .collect();
        panic!(
            "{artifact_name} {tag} not found in {} -- {}",
            tried.join(" or "),
            if target_os == "ios" {
                "run ./tool.bat test-all --target ios-simulator on a Mac (it provisions it)"
            } else {
                "run ./tool.bat build (it provisions wgpu-native), or set BUCKMINSTER_WGPU_NATIVE to an extracted release archive from https://github.com/gfx-rs/wgpu-native/releases"
            }
        );
    };
    let lib_dir = artifact_dir.join("lib");
    // Only the chosen library is watched: watching the absent candidates would rerun this script on every build. A later install into a higher-priority root goes unnoticed until the chosen one changes, which only matters when switching roots.
    println!(
        "cargo:rerun-if-changed={}",
        lib_dir.join(lib_file).display()
    );

    println!("cargo:rustc-link-search=native={}", lib_dir.display());
    // Read as DEP_WGPU_NATIVE_LIBDIR by dependents' build scripts (rll, host-desktop, ffi-dump) for their rpaths. Cargo doesn't propagate DEP_ metadata transitively, so each lists webgpu-sys directly.
    println!("cargo:libdir={}", lib_dir.display());
    if target_os == "windows" {
        println!("cargo:rustc-link-lib=dylib=wgpu_native.dll");
        // No rpath on windows: loaders need the dll dir on PATH (the tool's test commands arrange this) or the dll beside them (build-rust stages it into target/debug, tools/lib/buildtargets.py).
    } else {
        println!("cargo:rustc-link-lib=dylib=wgpu_native");
        // For this crate's test binaries under bare cargo. Build-script link args apply only to this package's targets, so the dev-machine path can't leak into a consumer's shipped artifacts.
        println!("cargo:rustc-link-arg=-Wl,-rpath,{}", lib_dir.display());
    }
}

// Where the tool installs an artifact: the checkout's root, then the user's.
fn artifact_dirs(manifest_dir: &Path, name: &str, tag: &str) -> [PathBuf; 2] {
    let local = manifest_dir.join("..").join("..").join(LOCAL_DIRNAME);
    [local, user_cache_dir()].map(|root| root.join(name).join(tag))
}

// Must match tools/lib/provision.py's LOCAL_DIRNAME and the artifact names in tools/lib/toolchains.py (provision_test pins them).
const LOCAL_DIRNAME: &str = ".tools";
const ARTIFACT_NAME: &str = "wgpu-native";
const ARTIFACT_NAME_IOS_SIMULATOR: &str = "wgpu-native-ios-simulator";
const ARTIFACT_NAME_ANDROID: &str = "wgpu-native-android";

// cfg!(target_os) in a build script reflects the build machine, which is right for locating its cache.
fn user_cache_dir() -> PathBuf {
    // Counterpart: tools/lib/provision.py::user_cache_root computes the same path; provision_test pins the two together.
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
    root.join("buckminster")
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
