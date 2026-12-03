"""Toolchain audit and user-local auto-provisioning. Policy (PLAN.md): the install floor is git + Python + platform C++ build tools; everything else is auto-provisioned user-local (pinned, no admin rights) or audited with exact install instructions."""

import dataclasses
import json
import os
import platform
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile
import urllib.request
import zipfile

from lib import util


@dataclasses.dataclass
class Toolchains:
    cargo: str
    dotnet: str
    wgpu_native: str
    dxc: str


def ensure_toolchains() -> Toolchains:
    ensure_cc()
    ensure_node()
    cargo = ensure_cargo()
    dotnet = ensure_dotnet()
    ensure_dotnet_wasm(dotnet)
    wgpu_native = ensure_wgpu_native()
    dxc = ensure_dxc()
    return Toolchains(cargo=cargo, dotnet=dotnet, wgpu_native=wgpu_native, dxc=dxc)


def tool_env(tc: Toolchains) -> dict[str, str]:
    """The environment a tool entry point hands to scons: this process's plus the resolved tool paths the build reads."""
    env = dict(os.environ)
    env["BUCKMINSTER_CARGO"] = tc.cargo
    env["BUCKMINSTER_DOTNET"] = tc.dotnet
    env["BUCKMINSTER_DXC"] = tc.dxc
    return env


def _exe(name: str) -> str:
    return name + util.platformswitch(linux="", windows=".exe", mac="")


def _download(url: str, dest: str) -> None:
    print(f"Downloading {url}")
    with urllib.request.urlopen(url, timeout=300) as response, open(dest, "wb") as out:
        shutil.copyfileobj(response, out)


# --- C compiler / linker (audit-and-instruct; Rust needs a platform linker) ---


def ensure_cc() -> None:
    if util.platformswitch(linux=False, windows=True, mac=False):
        _ensure_msvc()
        return
    for compiler in ["gcc", "clang", "cc"]:
        if shutil.which(compiler) is not None:
            return
    print("--------")
    print("Error: C/C++ compiler not found (Rust needs it as a linker).")
    print("Please install a compiler:")
    print("  Ubuntu/Debian: sudo apt install build-essential")
    print("  Arch: sudo pacman -S base-devel")
    print("  macOS: xcode-select --install")
    sys.exit(1)


def _ensure_msvc() -> None:
    vswhere = os.path.expandvars(r"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe")
    if os.path.exists(vswhere):
        try:
            result = subprocess.run(
                [vswhere, "-products", "*", "-version", "[17.0,)", "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-property", "installationPath", "-format", "json"],
                capture_output=True, text=True, timeout=10)
            if result.returncode == 0:
                for install in json.loads(result.stdout):
                    if os.path.exists(os.path.join(install.get("installationPath", ""), "VC", "Auxiliary", "Build", "vcvars64.bat")):
                        return
        except (subprocess.TimeoutExpired, FileNotFoundError, json.JSONDecodeError):
            pass
    print("--------")
    print("Error: MSVC Build Tools not found (Rust's Windows linker).")
    print("")
    print("Install one of the following:")
    print("  Visual Studio Build Tools (free): https://visualstudio.microsoft.com/downloads/ under 'Tools for Visual Studio'")
    print("  Visual Studio Community (free): https://visualstudio.microsoft.com/downloads/")
    print("")
    print("Under Workloads, select 'Desktop development with C++' (make sure a Windows SDK is checked in Installation Details).")
    print("If you already have it installed, run the Visual Studio Installer, click Modify, and verify the above.")
    sys.exit(1)


# --- Rust (auto-provision rustup user-local; the pin lives in rust-toolchain.toml) ---


_RUSTUP_INIT_URLS = {
    ("linux", "x86_64"): "https://static.rust-lang.org/rustup/dist/x86_64-unknown-linux-gnu/rustup-init",
    ("linux", "aarch64"): "https://static.rust-lang.org/rustup/dist/aarch64-unknown-linux-gnu/rustup-init",
    ("windows", "AMD64"): "https://static.rust-lang.org/rustup/dist/x86_64-pc-windows-msvc/rustup-init.exe",
    ("darwin", "x86_64"): "https://static.rust-lang.org/rustup/dist/x86_64-apple-darwin/rustup-init",
    ("darwin", "arm64"): "https://static.rust-lang.org/rustup/dist/aarch64-apple-darwin/rustup-init",
}


def _cargo_bin() -> str:
    # rustup-init honors CARGO_HOME, so we must too or a successful install looks broken afterwards.
    return os.path.join(os.environ.get("CARGO_HOME", os.path.join(os.path.expanduser("~"), ".cargo")), "bin")


def ensure_cargo() -> str:
    """Resolve cargo strictly through rustup -- a distro cargo silently ignores rust-toolchain.toml, which would make the toolchain pin decorative."""
    rustup = shutil.which("rustup")
    if rustup is None:
        candidate = os.path.join(_cargo_bin(), _exe("rustup"))
        if os.path.exists(candidate):
            rustup = candidate
    if rustup is None:
        _install_rustup()
        rustup = os.path.join(_cargo_bin(), _exe("rustup"))

    # Prefer the cargo proxy next to rustup (distro rustup packages keep their proxies outside ~/.cargo); fall back to the standard user-local location.
    for candidate in [os.path.join(os.path.dirname(rustup), _exe("cargo")), os.path.join(_cargo_bin(), _exe("cargo"))]:
        if os.path.exists(candidate):
            return candidate
    print("--------")
    print(f"Error: found rustup at {rustup} but no cargo proxy next to it or in {_cargo_bin()}.")
    print("The rustup installation looks broken; reinstall it from https://rustup.rs and re-run.")
    sys.exit(1)


def _install_rustup() -> None:
    key = (util.platformswitch(linux="linux", windows="windows", mac="darwin"), platform.machine())
    url = _RUSTUP_INIT_URLS.get(key)
    if url is None:
        print("--------")
        print(f"Error: no rustup-init download known for platform {key}.")
        print("Install rustup manually from https://rustup.rs and re-run.")
        sys.exit(1)
    print("rustup not found; installing it user-local (into ~/.cargo and ~/.rustup -- nothing system-wide is touched).")
    with tempfile.TemporaryDirectory() as tmp:
        installer = os.path.join(tmp, os.path.basename(url))
        _download(url, installer)
        os.chmod(installer, os.stat(installer).st_mode | stat.S_IXUSR)
        # No default toolchain: rustup installs the rust-toolchain.toml pin (with its components/targets) on first cargo use, and any other would be a wasted multi-hundred-MB download. Minimal profile: rustc/cargo/std only.
        util.run([installer, "-y", "--no-modify-path", "--profile", "minimal", "--default-toolchain", "none"])


# --- Node (audit-only; PATH node is the wasm-desktop target's engine and the wasm test runner) ---


# The Node major the wasm targets are verified against (docs/wasm-toolchain.md's matched set). Warn-only tripwire: newer V8s change wasm-EH flavor support, the "fails on Node, works in browser" glossary class.
_NODE_PIN = 24


def ensure_node() -> None:
    node = shutil.which("node")
    if node is None:
        print("--------")
        print("Error: node not found on PATH (it hosts the wasm-desktop target and runs the wasm test suites).")
        print("Install Node 24 from https://nodejs.org/ or your package manager (Arch: sudo pacman -S nodejs-lts-krypton; Ubuntu/Debian: sudo apt install nodejs).")
        sys.exit(1)
    try:
        result = subprocess.run([node, "--version"], capture_output=True, text=True, timeout=30)
        version = result.stdout.strip()
    except (subprocess.TimeoutExpired, OSError):
        version = ""
    if not version.startswith(f"v{_NODE_PIN}."):
        print(f"Warning: node is {version or 'unknown'}, verified pin is v{_NODE_PIN}.x; wasm-EH flavor support differs across V8 versions (docs/wasm-toolchain.md) -- run the re-verification checklist if wasm tests misbehave.")


# --- .NET wasm workload (auto-provisioned into a user-writable SDK such as the bootstrap's ~/.dotnet; a root-owned system SDK gets instructions, never auto-sudo) ---


# The emscripten the repo is verified against (docs/wasm-toolchain.md's matched set). A drift tripwire only; real verification is always link-and-run.
_EMSCRIPTEN_PIN = "3.1.56"


def ensure_dotnet_wasm(dotnet: str) -> None:
    """Audit the wasm-tools workload, which supplies the emscripten that links the Rust staticlib into the wasm hosts. Costs a ~1s `dotnet workload list` per tool invocation."""
    try:
        result = subprocess.run([dotnet, "workload", "list"], cwd=util.repo_root(), capture_output=True, text=True, timeout=120)
    except (subprocess.TimeoutExpired, OSError):
        result = None
    if result is None or result.returncode != 0:
        print("--------")
        print(f"Error: `{dotnet} workload list` failed; cannot verify the wasm-tools workload. Check the .NET SDK installation.")
        sys.exit(1)
    # Whole-token match: "wasm-tools-net8"/"-net9" are distinct down-level workload IDs and must not satisfy this check.
    if re.search(r"^wasm-tools(\s|$)", result.stdout, re.MULTILINE) is None:
        sdk_root = os.path.dirname(os.path.realpath(dotnet))
        if os.access(sdk_root, os.W_OK):
            print("wasm-tools workload not installed; installing it into the user-writable SDK (no admin rights needed).")
            util.run([dotnet, "workload", "install", "wasm-tools"], cwd=util.repo_root())
        else:
            print("--------")
            print("Error: the .NET wasm-tools workload is not installed (needed to link the Rust staticlib into the wasm hosts).")
            print("Two ways to fix it:")
            print(f"  1. dotnet workload install wasm-tools   (needs sudo: the SDK at {sdk_root} is not writable by this user)")
            print("  2. Remove the system dotnet from consideration (or just run this tool on a machine without one): the tool bootstrap will provision a user-local SDK into ~/.dotnet, where the workload install needs no admin rights.")
            sys.exit(1)
    _warn_on_emscripten_drift(dotnet)


def emsdk_env(dotnet: str) -> dict[str, str]:
    """Environment for cargo invocations that link wasm executables: the workload's emscripten, configured exactly as BrowserWasmApp.targets does (the pack's config is entirely env-var-driven), never a stray emsdk. Deliberate node split: emcc's internals run on the Node pack's node, while the test runner is PATH node, the wasm-desktop target's engine, so the Node pack stays off PATH."""
    packs = os.path.join(os.path.dirname(os.path.realpath(dotnet)), "packs")
    sdk_major = _dotnet_major(dotnet)
    rid = _dotnet_rid()
    sdk_pack = _emscripten_pack_dir(packs, "Sdk", rid, sdk_major)
    node_pack = _emscripten_pack_dir(packs, "Node", rid, sdk_major)
    cache_pack = _emscripten_pack_dir(packs, "Cache", rid, sdk_major)
    env = dict(os.environ)
    env["PATH"] = os.pathsep.join([os.path.join(sdk_pack, "tools", "emscripten"), os.path.join(sdk_pack, "tools", "bin"), env.get("PATH", "")])
    env["DOTNET_EMSCRIPTEN_LLVM_ROOT"] = os.path.join(sdk_pack, "tools", "bin")
    env["DOTNET_EMSCRIPTEN_BINARYEN_ROOT"] = os.path.join(sdk_pack, "tools")
    env["DOTNET_EMSCRIPTEN_NODE_JS"] = os.path.join(node_pack, "tools", "bin", _exe("node"))
    env["EM_CACHE"] = os.path.join(cache_pack, "tools", "emscripten", "cache")
    env["EM_FROZEN_CACHE"] = "1"
    env["PYTHONUTF8"] = "1"
    env["EM_WORKAROUND_PYTHON_BUG_34780"] = "1"
    # Emscripten defaults EXIT_RUNTIME=0, under which a browser-hosted exit() never fires Module.onExit, the hook wasmbrowser.py's sentinel relies on. emcc applies it at link; rustc uses emcc only as the linker, so it can't leak into compiles.
    env["EMCC_CFLAGS"] = "-sEXIT_RUNTIME=1"
    return env


def _dotnet_major(dotnet: str) -> int:
    try:
        result = subprocess.run([dotnet, "--version"], cwd=util.repo_root(), capture_output=True, text=True, timeout=120)
    except (subprocess.TimeoutExpired, OSError):
        result = None
    if result is None or result.returncode != 0:
        print("--------")
        print(f"Error: `{dotnet} --version` failed; cannot determine the SDK major version for emscripten pack selection.")
        sys.exit(1)
    return int(result.stdout.strip().split(".")[0])


def _dotnet_rid() -> str:
    os_part = util.platformswitch(linux="linux", windows="win", mac="osx")
    arch = {"x86_64": "x64", "AMD64": "x64", "aarch64": "arm64", "arm64": "arm64"}.get(platform.machine())
    if arch is None:
        print("--------")
        print(f"Error: unrecognized machine architecture {platform.machine()!r}; cannot locate emscripten packs.")
        sys.exit(1)
    return f"{os_part}-{arch}"


def _emscripten_pack_dir(packs: str, kind: str, rid: str, sdk_major: int) -> str:
    """Resolve one emscripten pack (Sdk/Node/Cache) at the pinned version: the highest pack-version dir matching the resolved SDK's major. Packs carry dirs for several SDK bands, and a cross-band pick would violate the matched set without tripping the version pin."""
    pack_root = os.path.join(packs, f"Microsoft.NET.Runtime.Emscripten.{_EMSCRIPTEN_PIN}.{kind}.{rid}")
    if not os.path.isdir(pack_root):
        found = sorted(name for name in os.listdir(packs) if name.startswith("Microsoft.NET.Runtime.Emscripten.")) if os.path.isdir(packs) else []
        print("--------")
        print(f"Error: emscripten pack {os.path.basename(pack_root)} not found (the pinned emscripten {_EMSCRIPTEN_PIN} is part of the matched set in docs/wasm-toolchain.md).")
        print(f"Emscripten packs present: {found or 'none'} -- if the pin moved, run the re-verification checklist and update _EMSCRIPTEN_PIN.")
        sys.exit(1)
    candidates: list[tuple[tuple[int, ...], str]] = []
    for name in os.listdir(pack_root):
        numbers = tuple(int(part) for part in name.split("-")[0].split(".") if part.isdigit())
        if numbers and numbers[0] == sdk_major:
            candidates.append((numbers, name))
    if not candidates:
        print("--------")
        print(f"Error: {pack_root} has no pack-version dir matching SDK major {sdk_major} (found: {sorted(os.listdir(pack_root))}).")
        sys.exit(1)
    chosen = os.path.join(pack_root, max(candidates)[1])
    print(f"emscripten {kind} pack: {chosen}")
    return chosen


def _warn_on_emscripten_drift(dotnet: str) -> None:
    # Warn-only: a version mismatch is a cue to re-run the docs/wasm-toolchain.md checklist, not proof of breakage (nor is a match proof of health; link-and-run is).
    packs = os.path.join(os.path.dirname(os.path.realpath(dotnet)), "packs")
    if not os.path.isdir(packs):
        return
    found: list[str] = []
    for name in os.listdir(packs):
        if name.startswith("Microsoft.NET.Runtime.Emscripten.") and ".Sdk" in name:
            found.append(name.removeprefix("Microsoft.NET.Runtime.Emscripten.").split(".Sdk")[0])
    if found and _EMSCRIPTEN_PIN not in found:
        print(f"Warning: the SDK's emscripten pack(s) {sorted(set(found))} differ from the verified pin {_EMSCRIPTEN_PIN}; run the re-verification checklist in docs/wasm-toolchain.md.")


# --- wgpu-native (auto-provision user-local; the pin lives in src/webgpu-sys/wgpu-native-version) ---


# Release assets only (debug archives are for debugging wgpu itself). Keyed like _RUSTUP_INIT_URLS; windows is the msvc build because the MSVC install floor makes x86_64-pc-windows-msvc the host triple.
_WGPU_NATIVE_ASSETS = {
    ("linux", "x86_64"): "wgpu-linux-x86_64-release.zip",
    ("linux", "aarch64"): "wgpu-linux-aarch64-release.zip",
    ("windows", "AMD64"): "wgpu-windows-x86_64-msvc-release.zip",
    ("darwin", "x86_64"): "wgpu-macos-x86_64-release.zip",
    ("darwin", "arm64"): "wgpu-macos-aarch64-release.zip",
}

_WGPU_HEADERS = ["webgpu.h", "wgpu.h"]


def _wgpu_native_pin() -> str:
    with open(os.path.join(util.repo_root(), "src", "webgpu-sys", "wgpu-native-version"), "r", encoding="utf-8") as handle:
        return handle.read().strip()


def _cache_root() -> str:
    # Counterpart: src/webgpu-sys/build.rs computes this same path so bare cargo works after any one tool run; the two must not drift.
    return util.platformswitch(
        linux=os.path.join(os.environ.get("XDG_CACHE_HOME", os.path.join(os.path.expanduser("~"), ".cache")), "buckminster"),
        windows=os.path.join(os.environ.get("LOCALAPPDATA", os.path.join(os.path.expanduser("~"), "AppData", "Local")), "buckminster"),
        mac=os.path.join(os.path.expanduser("~"), "Library", "Caches", "buckminster"),
    )


def _wgpu_header_mismatches(artifact_dir: str) -> list[str]:
    """Headers in the artifact that differ from the vendored copies, newline-normalized (the windows archives ship CRLF; gitattributes normalizes the vendored copies to LF)."""
    vendor = os.path.join(util.repo_root(), "src", "webgpu-sys", "vendor")
    mismatched: list[str] = []
    for name in _WGPU_HEADERS:
        try:
            with open(os.path.join(artifact_dir, "include", "webgpu", name), "rb") as handle:
                artifact_bytes = handle.read().replace(b"\r\n", b"\n")
        except OSError:
            mismatched.append(name)
            continue
        with open(os.path.join(vendor, name), "rb") as handle:
            vendored_bytes = handle.read().replace(b"\r\n", b"\n")
        if artifact_bytes != vendored_bytes:
            mismatched.append(name)
    return mismatched


def ensure_wgpu_native() -> str:
    """Resolve the wgpu-native prebuilt (the desktop WebGPU provider the RLL links against), fetching the pinned release user-local on first use. Headers are re-verified against the vendored copies on every resolution, so the lockstep rule (PLAN.md, "webgpu.h divergence") never depends on a warm cache."""
    tag = _wgpu_native_pin()
    override = os.environ.get("BUCKMINSTER_WGPU_NATIVE")
    if override is not None:
        # The override exists for testing custom wgpu-native builds, so header drift only warns here, but loudly.
        mismatched = _wgpu_header_mismatches(override)
        if mismatched:
            print(f"Warning: BUCKMINSTER_WGPU_NATIVE={override} ships {', '.join(mismatched)} differing from (or missing against) src/webgpu-sys/vendor; the committed bindings were generated from the vendored headers and may not match this library's ABI.")
        return override
    dest = os.path.join(_cache_root(), "wgpu-native", tag)
    if not os.path.isdir(os.path.join(dest, "lib")):
        # A dest without lib/ is a broken or pruned install; clear it so the staging rename below can land instead of "succeeding" against the wreckage forever.
        shutil.rmtree(dest, ignore_errors=True)
        _install_wgpu_native(tag, dest)
    mismatched = _wgpu_header_mismatches(dest)
    if mismatched:
        print("--------")
        print(f"Error: the wgpu-native artifact at {dest} ships {', '.join(mismatched)} differing from src/webgpu-sys/vendor.")
        print("The vendored headers, the committed bindings, and the wgpu-native pin move in lockstep or not at all: after bumping src/webgpu-sys/wgpu-native-version, re-copy both headers from the new release archive and run ./tool.bat webgpu-bindgen (src/webgpu-sys/vendor/VERSION.txt has the steps).")
        sys.exit(1)
    return dest


def _install_wgpu_native(tag: str, dest: str) -> None:
    key = (util.platformswitch(linux="linux", windows="windows", mac="darwin"), platform.machine())
    asset = _WGPU_NATIVE_ASSETS.get(key)
    if asset is None:
        print("--------")
        print(f"Error: no wgpu-native release asset known for platform {key}.")
        print(f"Download the matching archive for {tag} from https://github.com/gfx-rs/wgpu-native/releases, extract it, and point BUCKMINSTER_WGPU_NATIVE at the extracted directory.")
        sys.exit(1)
    url = f"https://github.com/gfx-rs/wgpu-native/releases/download/{tag}/{asset}"
    print(f"wgpu-native {tag} not found; installing it user-local into {dest} (nothing system-wide is touched).")
    # Stage inside the cache root: the rename-into-place that keeps an interrupted install from half-existing must stay on one filesystem. mkdtemp so concurrent runs can't rmtree each other's staging.
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    staging = tempfile.mkdtemp(prefix=".staging-", dir=os.path.dirname(dest))
    archive = os.path.join(staging, asset)
    _download(url, archive)
    with zipfile.ZipFile(archive) as bundle:
        bundle.extractall(staging)
    os.remove(archive)
    try:
        os.rename(staging, dest)
    except OSError:
        # A concurrent run winning the rename race is success, but only if dest has lib/; anything else stays a loud failure.
        if os.path.isdir(os.path.join(dest, "lib")):
            shutil.rmtree(staging, ignore_errors=True)
        else:
            raise


# --- DXC (auto-provision user-local; the pin is _DXC_TAG) ---


# The HLSL compiler of the shader build (tools/lib/shadergen.py). Microsoft publishes prebuilts for these two platforms only; elsewhere the engine does not build (an accepted limitation, ARCHITECTURE.md "Shaders"). Asset names carry build dates and irregular spellings ("x86_x64"), so each is recorded verbatim rather than derived from the tag. Bumping: pick a release at least two weeks old, update the tag and both names, and rerun the full test suite (the triangle golden test pins the pipeline's output).
_DXC_TAG = "v1.9.2609"
_DXC_ASSETS = {
    ("linux", "x86_64"): ("linux_dxc_2026_09_28.x86_x64.tar.gz", os.path.join("bin", "dxc")),
    ("windows", "AMD64"): ("dxc_2026_09_29.zip", os.path.join("bin", "x64", "dxc.exe")),
}


def ensure_dxc() -> str:
    """Resolve the DXC executable, fetching the pinned release user-local on first use. BUCKMINSTER_DXC overrides with a dxc executable of your own (and is what the tool entry points export to the build, so the build and the override share one meaning)."""
    override = os.environ.get("BUCKMINSTER_DXC")
    if override is not None:
        if not os.path.isfile(override):
            print("--------")
            print(f"Error: BUCKMINSTER_DXC={override} is not a file; point it at a dxc executable.")
            sys.exit(1)
        return override
    key = (util.platformswitch(linux="linux", windows="windows", mac="darwin"), platform.machine())
    release = _DXC_ASSETS.get(key)
    if release is None:
        print("--------")
        print(f"Error: Microsoft publishes no DXC prebuilt for platform {key}, and the shader build needs DXC.")
        print("Build DXC from https://github.com/microsoft/DirectXShaderCompiler (any release compatible with " + _DXC_TAG + ") and point BUCKMINSTER_DXC at its dxc executable.")
        sys.exit(1)
    asset, relative_exe = release
    dest = os.path.join(_cache_root(), "dxc", _DXC_TAG)
    exe = os.path.join(dest, relative_exe)
    if not os.path.isfile(exe):
        # A dest without the executable is a broken or pruned install; clear it so the staging rename can land.
        shutil.rmtree(dest, ignore_errors=True)
        _install_dxc(asset, dest, relative_exe)
    return exe


def _install_dxc(asset: str, dest: str, relative_exe: str) -> None:
    url = f"https://github.com/microsoft/DirectXShaderCompiler/releases/download/{_DXC_TAG}/{asset}"
    print(f"DXC {_DXC_TAG} not found; installing it user-local into {dest} (nothing system-wide is touched).")
    # Same staging-then-rename discipline as _install_wgpu_native.
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    staging = tempfile.mkdtemp(prefix=".staging-", dir=os.path.dirname(dest))
    archive = os.path.join(staging, asset)
    _download(url, archive)
    if asset.endswith(".zip"):
        with zipfile.ZipFile(archive) as bundle:
            bundle.extractall(staging)
    else:
        with tarfile.open(archive) as bundle:
            bundle.extractall(staging, filter="data")
    os.remove(archive)
    try:
        os.rename(staging, dest)
    except OSError:
        # A concurrent run winning the rename race is success, but only if dest has the executable.
        if os.path.isfile(os.path.join(dest, relative_exe)):
            shutil.rmtree(staging, ignore_errors=True)
        else:
            raise


# --- .NET SDK (auto-provision user-local; the pin lives in global.json) ---


def ensure_dotnet() -> str:
    """Resolve the .NET SDK. `dotnet --version` at the repo root applies global.json and fails when unsatisfiable, so never reimplement rollForward. A provisioned ~/.dotnet beats PATH so a distro install can't shadow the pin."""
    provisioned = os.path.join(os.path.expanduser("~"), ".dotnet", _exe("dotnet"))
    candidates = [provisioned]
    on_path = shutil.which("dotnet")
    if on_path is not None:
        candidates.append(on_path)
    for candidate in candidates:
        if os.path.exists(candidate) and _dotnet_satisfies(candidate):
            return candidate
    _install_dotnet()
    if not _dotnet_satisfies(provisioned):
        print("--------")
        print("Error: installed a .NET SDK but it still doesn't satisfy global.json; check the installer output above.")
        sys.exit(1)
    return provisioned


def _dotnet_satisfies(dotnet: str) -> bool:
    try:
        result = subprocess.run([dotnet, "--version"], cwd=util.repo_root(), capture_output=True, timeout=120)
    except (subprocess.TimeoutExpired, OSError):
        return False
    return result.returncode == 0


def _install_dotnet() -> None:
    global_json = os.path.join(util.repo_root(), "global.json")
    print("No .NET SDK satisfying global.json found; installing one user-local into ~/.dotnet (nothing system-wide is touched).")
    with tempfile.TemporaryDirectory() as tmp:
        if util.platformswitch(linux=False, windows=True, mac=False):
            script = os.path.join(tmp, "dotnet-install.ps1")
            _download("https://dot.net/v1/dotnet-install.ps1", script)
            util.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-JSonFile", global_json])
        else:
            script = os.path.join(tmp, "dotnet-install.sh")
            _download("https://dot.net/v1/dotnet-install.sh", script)
            util.run(["bash", script, "--jsonfile", global_json])
