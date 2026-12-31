"""The toolchains each tool command needs, resolved up front by the rule in provision.py: probe for what's present and use it (existing roots included), install what's missing at the user's install preference (local, user or system, provision.Scope), and offer anything needing admin rights as an install/abort/install-all prompt. Policy: PLAN.md "Install-requirement policy"."""

import dataclasses
import enum
import json
import os
import re
import shutil
import stat
import subprocess
import sys
import tempfile
from collections.abc import Callable

from lib import androidprocessor
from lib import androidsdk
from lib import binaryid
from lib import dxc
from lib import linuxlibraries
from lib import notices
from lib import patchedcrates
from lib import provision
from lib import rustc
from lib import softvulkan
from lib import util
from lib.arch import Arch


class Need(enum.Enum):
    RUST = "rust"
    DOTNET = "dotnet"
    WGPU_NATIVE = "wgpu-native"
    DXC = "dxc"
    EMDAWNWEBGPU = "emdawnwebgpu"
    NODE = "node"
    CHROME = "chrome"
    FIREFOX = "firefox"
    # The system's Safari and its safaridriver, enabled for automation: never ours (PLAN.md "Install-requirement policy"), and nothing to provision off macOS, where no Safari row runs.
    SAFARI = "safari"
    # The Android emulator and what a virtual device runs on (lib/androidsdk.py DEVICE_PACKAGES), under Google's license, which the user accepts first.
    ANDROID_DEVICE = "android-device"
    CHROMIUM_ANDROID = "chromium-android"
    # What building an Android app takes beyond a desktop one, Google's part of it (lib/androidsdk.py BUILD_PACKAGES) under the same license: with it come .NET's android workload, where .NET is needed too, wgpu-native's builds for Android, and Rust's std for them.
    ANDROID_BUILD = "android-build"
    # The Java that Google's build tools run on.
    JDK = "jdk"
    # Rust's std for the emulator, which is all that linting for Android takes.
    ANDROID_LINT = "android-lint"
    WINDOWED_SMOKE = "windowed-smoke"
    # A software Vulkan driver, for native rendering on machines with no GPU: lavapipe on Linux.
    SOFTWARE_VULKAN = "software-vulkan"
    # The pinned Rust toolchain's llvm-tools component (llvm-profdata, llvm-cov), which only coverage reads; not in rust-toolchain.toml, so no other command downloads it.
    LLVM_TOOLS = "llvm-tools"
    REPORTGENERATOR = "reportgenerator"
    COVERLET = "coverlet"
    # What GPU validation needs beyond the engine's own switch (lib/gpuvalidation.py): the Vulkan validation layer on Linux and Windows, and D3D12's debug layer on Windows. Nothing on macOS, whose Metal validation is the OS's.
    GPU_VALIDATION = "gpu-validation"
    # What building the engine's native half for the iOS Simulator takes beyond RUST: the target's std and, on a Mac, where alone it links, wgpu-native's build for it.
    IOS_SIMULATOR_NATIVE = "ios-simulator-native"
    # The system libraries a Linux export links against in place of this machine's (lib/linuxlibraries.py), and nothing to provision off Linux: glibc, and what pkg-config finds.
    LINUX_SYSROOT = "linux-sysroot"
    LINUX_PKGCONFIG = "linux-pkgconfig"
    # Xcode's iOS Simulator with a runtime: never ours, being under Apple's license, and nothing to provision off macOS.
    SIMULATOR = "simulator"


# What each command resolves before it starts, so a command never provisions (or prompts for) what it doesn't use: no Chrome or Xvfb for a build. A command's set covers the commands it runs as subprocesses, or their resolution (and any prompt) would land after its own work.
BUILD = frozenset({Need.RUST, Need.DOTNET, Need.WGPU_NATIVE, Need.DXC, Need.EMDAWNWEBGPU})
# A desktop export's native half links the pinned system libraries; the build's codegen before it, the machine's own.
EXPORT_DESKTOP = BUILD | {Need.LINUX_SYSROOT, Need.LINUX_PKGCONFIG}
# A desktop run builds the native half and the project, never the wasm link.
RUN_DESKTOP = BUILD - {Need.EMDAWNWEBGPU}
# An iOS Simulator run builds the native half for the simulator besides; the codegen still links the host's wgpu-native.
RUN_IOS_SIMULATOR = RUN_DESKTOP | {Need.IOS_SIMULATOR_NATIVE, Need.SIMULATOR}
# An Android emulator run, likewise.
RUN_ANDROID_EMULATOR = RUN_DESKTOP | {Need.ANDROID_BUILD, Need.JDK, Need.ANDROID_DEVICE}
# And one on a phone.
RUN_ANDROID_DEVICE = RUN_ANDROID_EMULATOR - {Need.ANDROID_DEVICE}
# pyright runs on Node; clippy runs webgpu-sys's build script, which links wgpu-native, and lints for the iOS Simulator and Android too.
CHECK = frozenset({Need.RUST, Need.WGPU_NATIVE, Need.NODE, Need.IOS_SIMULATOR_NATIVE, Need.ANDROID_LINT})
# test's tail runs check and api; its suites render, validated unless --gpu-validation off says otherwise (lib/gpuvalidation.py needs), and on the software driver where the machine has no GPU.
TEST = BUILD | CHECK | {Need.GPU_VALIDATION, Need.SOFTWARE_VULKAN}
# Coverage builds the native half and the codegen, never the wasm link, and runs the native tests (GPU ones on a software driver).
COVERAGE = RUN_DESKTOP | {Need.SOFTWARE_VULKAN, Need.WINDOWED_SMOKE, Need.LLVM_TOOLS, Need.REPORTGENERATOR, Need.COVERLET}


def command_needs(command: str) -> frozenset[Need] | None:
    """What a tool.bat command resolves before it starts: its module's NEEDS, or None for a command that resolves nothing (or isn't one). Loaded from tools/<command>.py, so the command is its one home."""
    if command not in util.command_names():
        return None
    module = util.load_command(command)
    needs: object = getattr(module, "NEEDS", None)
    if needs is None:
        return None
    if not isinstance(needs, frozenset) or not all(isinstance(need, Need) for need in needs):  # pyright: ignore[reportUnknownVariableType]
        raise RuntimeError(f"tools/{command}.py: NEEDS must be a frozenset of toolchains.Need")
    return frozenset(need for need in needs if isinstance(need, Need))  # pyright: ignore[reportUnknownVariableType]


# What every Android need waits on (androidsdk.unusable), and the JDK, which only they have a use for.
ANDROID_NEEDS = frozenset({Need.ANDROID_DEVICE, Need.ANDROID_BUILD, Need.JDK, Need.CHROMIUM_ANDROID})


def without_unusable_android(needs: frozenset[Need]) -> frozenset[Need]:
    """`needs` less the Android ones where this machine can't have them, saying so: for `provision --resolve`, which readies a machine for whatever of a command it can run, and mustn't stop at a license nobody there has accepted."""
    if not needs & ANDROID_NEEDS:
        return needs
    reason = androidsdk.unusable()
    if reason is None:
        return needs
    print(f"Leaving out what the Android rows need: {reason}.")
    return needs - ANDROID_NEEDS


class Toolchains:
    """The resolved toolchains of one run; reading one the command didn't declare is a bug in that command's Need set, so it raises rather than returning None."""

    def __init__(self, resolved: dict[Need, str]) -> None:
        self._resolved = resolved

    def has(self, need: Need) -> bool:
        return need in self._resolved

    def _get(self, need: Need) -> str:
        value = self._resolved.get(need)
        if value is None:
            raise RuntimeError(f"{need.value} was not resolved; add Need.{need.name} to this command's needs (tools/lib/toolchains.py)")
        return value

    @property
    def cargo(self) -> str:
        return self._get(Need.RUST)

    @property
    def dotnet(self) -> str:
        return self._get(Need.DOTNET)

    @property
    def wgpu_native(self) -> str:
        return self._get(Need.WGPU_NATIVE)

    @property
    def dxc(self) -> str:
        return self._get(Need.DXC)

    @property
    def emdawnwebgpu(self) -> str:
        return self._get(Need.EMDAWNWEBGPU)

    @property
    def node(self) -> str:
        return self._get(Need.NODE)

    @property
    def chrome(self) -> str:
        return self._get(Need.CHROME)

    @property
    def firefox(self) -> str:
        return self._get(Need.FIREFOX)

    @property
    def safaridriver(self) -> str:
        return self._get(Need.SAFARI)

    @property
    def android_sdk(self) -> str:
        """The root of the SDK packages a virtual device needs (androidemulator.for_run)."""
        return self._get(Need.ANDROID_DEVICE)

    @property
    def chromium_android(self) -> str:
        """Chromium's .apk."""
        return self._get(Need.CHROMIUM_ANDROID)

    @property
    def android_build_sdk(self) -> str:
        """The root of the SDK packages that build an app, the NDK among them."""
        return self._get(Need.ANDROID_BUILD)

    @property
    def jdk(self) -> str:
        """The root of a JDK, as JAVA_HOME names one."""
        return self._get(Need.JDK)

    @property
    def linux_sysroot(self) -> str:
        return self._get(Need.LINUX_SYSROOT)

    @property
    def linux_pkgconfig(self) -> str:
        return self._get(Need.LINUX_PKGCONFIG)

    @property
    def vulkan_layer_dir(self) -> str | None:
        """The dir holding a Vulkan validation layer the loader wouldn't find by itself, for VK_ADD_LAYER_PATH; None where the system's is found without it."""
        return self._get(Need.GPU_VALIDATION) or None

    @property
    def llvm_tools(self) -> str:
        """The dir holding llvm-profdata and llvm-cov."""
        return self._get(Need.LLVM_TOOLS)

    @property
    def reportgenerator(self) -> str:
        """ReportGenerator.dll, which runs under dotnet."""
        return self._get(Need.REPORTGENERATOR)

    @property
    def coverlet(self) -> str:
        """coverlet.console.dll, which runs under dotnet."""
        return self._get(Need.COVERLET)


def ensure_toolchains(needs: frozenset[Need]) -> Toolchains:
    """Resolve `needs`: downloads first (they need no admin rights), then every missing system prerequisite in one prompt pass, before the command does any work. Also adjusts this process's environment (RUSTUP_HOME for a local Rust, PATH and DOTNET_ROOT for a non-system .NET, PATH for a provisioned Node), which every child inherits: the tool process is one run, and its environment is that run's."""
    repo = util.repo_root()
    session = provision.Session.from_environment(repo)
    try:
        provision.ensure_worktree_link(repo)
        resolved: dict[Need, str] = {}
        prerequisites: list[provision.Prerequisite] = []
        if Need.RUST in needs:
            resolved[Need.RUST] = _ensure_cargo(session)
            # Before anything runs cargo: the workspace's [patch] reaches crates.io's crates through the patched trees, and cargo can't resolve without them.
            patchedcrates.ensure(session)
            # Rust links through the platform C toolchain.
            prerequisites.append(_COMPILER)
            if _LIBUDEV is not None:
                prerequisites.append(_LIBUDEV)
        if Need.DOTNET in needs:
            resolved[Need.DOTNET] = _ensure_dotnet(session)
        if Need.WGPU_NATIVE in needs:
            resolved[Need.WGPU_NATIVE] = _ensure_wgpu_native(session)
        if Need.LINUX_SYSROOT in needs and sys.platform.startswith("linux"):
            resolved[Need.LINUX_SYSROOT] = linuxlibraries.ensure_sysroot(session)
        if Need.LINUX_PKGCONFIG in needs and sys.platform.startswith("linux"):
            resolved[Need.LINUX_PKGCONFIG] = linuxlibraries.ensure_pkgconfig(session)
        if Need.SIMULATOR in needs and sys.platform.startswith("darwin"):
            prerequisites.append(_SIMULATOR)
        # A DXC built from source needs the compiler first, so it resolves after the prerequisites.
        dxc_after_prerequisites = Need.DXC in needs and dxc.builds_from_source(session)
        if dxc_after_prerequisites:
            # In place of the one Rust needs, which a machine with a C compiler alone already has.
            prerequisites = [prerequisite for prerequisite in prerequisites if prerequisite is not _COMPILER] + [_CXX_COMPILER]
        elif Need.DXC in needs:
            resolved[Need.DXC] = dxc.ensure(session)
        if Need.EMDAWNWEBGPU in needs:
            resolved[Need.EMDAWNWEBGPU] = _ensure_emdawnwebgpu(session)
        if Need.NODE in needs:
            resolved[Need.NODE] = _ensure_node(session)
        if Need.LLVM_TOOLS in needs:
            resolved[Need.LLVM_TOOLS] = _ensure_llvm_tools(session, resolved[Need.RUST])
        if Need.REPORTGENERATOR in needs:
            resolved[Need.REPORTGENERATOR] = os.path.join(provision.resolve_artifact(session, REPORTGENERATOR), provision.artifact_asset(REPORTGENERATOR).probe)
        if Need.COVERLET in needs:
            resolved[Need.COVERLET] = os.path.join(provision.resolve_artifact(session, COVERLET), provision.artifact_asset(COVERLET).probe)
        if Need.CHROME in needs:
            chrome = _ensure_chrome(session)
            resolved[Need.CHROME] = chrome
            if sys.platform.startswith("linux"):
                prerequisites.append(_chrome_libraries(chrome))
        if Need.FIREFOX in needs:
            firefox = _ensure_firefox(session)
            resolved[Need.FIREFOX] = firefox
            if sys.platform.startswith("linux"):
                prerequisites.append(_firefox_libraries(firefox))
        if Need.SAFARI in needs and sys.platform.startswith("darwin"):
            resolved[Need.SAFARI] = _ensure_safaridriver()
            prerequisites += _SAFARI_PREREQUISITES
        if Need.ANDROID_DEVICE in needs:
            prerequisites.append(_KVM)
            resolved[Need.ANDROID_DEVICE] = androidsdk.ensure(session, androidsdk.DEVICE_PACKAGES)
        if Need.CHROMIUM_ANDROID in needs:
            resolved[Need.CHROMIUM_ANDROID] = os.path.join(provision.resolve_artifact(session, CHROMIUM_ANDROID), provision.artifact_asset(CHROMIUM_ANDROID).probe)
        if Need.ANDROID_BUILD in needs:
            resolved[Need.ANDROID_BUILD] = androidsdk.ensure(session, androidsdk.BUILD_PACKAGES)
            for processor in androidprocessor.ALL:
                _checked_wgpu_native(session, wgpu_native_android_artifact(processor))
            if Need.DOTNET in needs:
                _ensure_android_workload(session, resolved[Need.DOTNET])
        if Need.JDK in needs:
            resolved[Need.JDK] = os.path.join(provision.resolve_artifact(session, _JDK), _JDK_TOP)
        # The browsers' no-sync shim is built from source (lib/nosync.py), with the compiler Rust's linker needs.
        browsers_here = (Need.CHROME in needs or Need.FIREFOX in needs) and sys.platform.startswith("linux")
        if browsers_here and _COMPILER not in prerequisites and _CXX_COMPILER not in prerequisites:
            prerequisites.append(_COMPILER)
        if Need.WINDOWED_SMOKE in needs and sys.platform.startswith("linux"):
            # Imported here: xsession owns the smokes' prerequisites, and nothing else needs its module loaded.
            from lib import xsession
            prerequisites.extend(xsession.PREREQUISITES)
        if Need.SOFTWARE_VULKAN in needs and sys.platform.startswith("linux"):
            icd = provision.resolve(session, "lavapipe (software Vulkan)", softvulkan.routes(repo, provision.package_manager()))
            prerequisites.append(softvulkan.VULKAN_LOADER)
            resolved[Need.SOFTWARE_VULKAN] = icd
            # Exported, as PATH and DOTNET_ROOT are: the drivers that point a child at it (softvulkan.vulkan_env_only and vulkan_env_added) run deep inside the browser and smoke machinery, and in child tool commands.
            os.environ[softvulkan.ICD_ENV] = icd
            # Here, once, before any of the children that would race to make it.
            softvulkan.ensure_mesa_temp_dir(os.environ, softvulkan.mesa_temp_dir())
            print(f"Software Vulkan: {icd}")
        if Need.GPU_VALIDATION in needs:
            resolved[Need.GPU_VALIDATION] = _ensure_vulkan_layer(session)
            prerequisites += _GPU_VALIDATION_PREREQUISITES
        if prerequisites:
            provision.require(session, prerequisites, provision.package_manager())
        if browsers_here:
            from lib import nosync
            nosync.ensure(session, c_compiler())
        if dxc_after_prerequisites:
            resolved[Need.DXC] = dxc.ensure(session)
        # After the prerequisites too: installing it runs the developer tools.
        if Need.IOS_SIMULATOR_NATIVE in needs:
            _ensure_rust_target(session, resolved[Need.RUST], notices.IOS_SIMULATOR_TRIPLE)
        if Need.ANDROID_LINT in needs:
            _ensure_rust_target(session, resolved[Need.RUST], androidprocessor.EMULATOR.triple)
        if Need.ANDROID_BUILD in needs and Need.RUST in needs:
            for processor in androidprocessor.ALL:
                _ensure_rust_target(session, resolved[Need.RUST], processor.triple)
        if Need.IOS_SIMULATOR_NATIVE in needs and sys.platform.startswith("darwin"):
            resolved[Need.IOS_SIMULATOR_NATIVE] = _checked_wgpu_native(session, wgpu_native_ios_simulator_artifact())
            if WGPU_NATIVE_OVERRIDE in os.environ:
                print(f"{WGPU_NATIVE_OVERRIDE} names a wgpu-native for this machine; the iOS Simulator's stays the pinned release.")
    except provision.Abort as error:
        print("--------")
        print(f"Error: {error}")
        sys.exit(1)
    return Toolchains(resolved)


def tool_env(tc: Toolchains) -> dict[str, str]:
    """The environment a tool entry point hands to scons: this process's (already adjusted by ensure_toolchains) plus the resolved tool paths the build reads."""
    env = dict(os.environ)
    env["BUCKMINSTER_CARGO"] = tc.cargo
    env["BUCKMINSTER_DOTNET"] = tc.dotnet
    env["BUCKMINSTER_DXC"] = tc.dxc
    # Only builds that link wasm resolve it; a build step that reads it unset fails naming the variable (buildtargets._tool_env).
    if tc.has(Need.EMDAWNWEBGPU):
        env["BUCKMINSTER_EMDAWNWEBGPU"] = tc.emdawnwebgpu
    if tc.has(Need.ANDROID_BUILD):
        env["BUCKMINSTER_ANDROID_NDK"] = android_ndk(tc)
    if tc.has(Need.LINUX_SYSROOT):
        env["BUCKMINSTER_LINUX_SYSROOT"] = tc.linux_sysroot
    if tc.has(Need.LINUX_PKGCONFIG):
        env["BUCKMINSTER_LINUX_PKGCONFIG"] = tc.linux_pkgconfig
    return env


def android_ndk(tc: Toolchains) -> str:
    return os.path.join(tc.android_build_sdk, *androidsdk.NDK.path.split("/"))


def _exe(name: str) -> str:
    return name + util.platformswitch(linux="", windows=".exe", mac="")


def _prepend_path(directory: str) -> None:
    os.environ["PATH"] = os.pathsep.join([directory, os.environ.get("PATH", "")])


def _emulates_x64() -> bool:
    """Whether this machine runs x64 programs too, emulated, as ARM64 Windows does: a toolchain found on one may be the wrong one, whose .NET would publish for, and whose Rust build for, a machine this isn't."""
    return util.platformswitch(linux=False, windows=True, mac=False) and Arch.current() is Arch.ARM64


def _built_for_this_machine(program: str) -> bool:
    """Whether `program`, or a library, is this machine's own rather than one it could only emulate; always true where nothing is emulated. A file that isn't a native binary at all, such as a script standing in for one, isn't."""
    if not _emulates_x64():
        return True
    with open(program, "rb") as handle:
        # A PE file's headers come first, within a page or so.
        header = handle.read(4096)
    try:
        return binaryid.architecture(header) == Arch.current()
    except binaryid.BinaryError:
        return False


def _read_text(path: str) -> str:
    with open(path, "r", encoding="utf-8") as handle:
        return handle.read()


# --- The C/C++ compiler: Rust's linker on every platform ---


def c_compiler() -> str | None:
    """The C compiler on PATH (gcc, clang or cc), or None."""
    return next((found for found in (shutil.which(compiler) for compiler in ("gcc", "clang", "cc")) if found is not None), None)


def _gcc_family_present() -> bool:
    return c_compiler() is not None


_VSWHERE = os.path.expandvars(r"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe")
# The component holding the compiler for each architecture, and the script that sets its environment up, whose presence says it's there.
_MSVC = {
    Arch.X64: ("Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "vcvars64.bat"),
    Arch.ARM64: ("Microsoft.VisualStudio.Component.VC.Tools.ARM64", "vcvarsarm64.bat"),
}


def _vs_installs(requires: list[str]) -> list[str]:
    """Installation paths of Visual Studio 2022+ instances having every component in `requires`."""
    if not os.path.exists(_VSWHERE):
        return []
    # -utf8: otherwise vswhere writes the console's code page, which UTF-8 mode would refuse to decode.
    command = [_VSWHERE, "-products", "*", "-version", "[17.0,)", "-property", "installationPath", "-format", "json", "-utf8"]
    if requires:
        command += ["-requires"] + requires
    try:
        result = subprocess.run(command, capture_output=True, text=True, timeout=30)
    except (subprocess.TimeoutExpired, OSError) as error:
        raise provision.Abort(f"vswhere failed ({error}); cannot tell whether MSVC is installed")
    if result.returncode != 0:
        raise provision.Abort(f"vswhere failed with exit code {result.returncode}: {result.stderr.strip()}")
    return [install.get("installationPath", "") for install in json.loads(result.stdout or "[]")]


def _msvc_present() -> bool:
    component, script = _MSVC[Arch.current()]
    return any(os.path.exists(os.path.join(path, "VC", "Auxiliary", "Build", script)) for path in _vs_installs([component]))


def _msvc_command(manager: str | None) -> list[str] | None:
    component, _ = _MSVC[Arch.current()]
    # Visual Studio without the C++ component: its own installer adds it (winget would report it already installed). Both raise their own UAC prompt.
    existing = _vs_installs([])
    if existing:
        installer = os.path.join(os.path.dirname(_VSWHERE), "vs_installer.exe")
        return [installer, "modify", "--installPath", existing[0], "--add", component, "--add", "Microsoft.VisualStudio.Component.Windows11SDK.22621", "--passive", "--norestart"]
    if manager == "winget":
        return ["winget", "install", "--id", "Microsoft.VisualStudio.2022.BuildTools", "--exact", "--accept-package-agreements", "--accept-source-agreements", "--override", f"--passive --wait --add {component} --add Microsoft.VisualStudio.Component.Windows11SDK.22621"]
    return None


_COMPILER = util.platformswitch(
    linux=provision.Prerequisite(
        name="a C/C++ compiler",
        purpose="Rust's linker",
        present=_gcc_family_present,
        packages={"pacman": ("base-devel",), "apt-get": ("build-essential",), "dnf": ("gcc", "gcc-c++", "make")},
        manual="install gcc or clang with your package manager",
    ),
    windows=provision.Prerequisite(
        name="MSVC Build Tools",
        purpose="Rust's Windows linker",
        present=_msvc_present,
        command=_msvc_command,
        manual="install Visual Studio Build Tools (https://visualstudio.microsoft.com/downloads/, under 'Tools for Visual Studio') with 'Desktop development with C++' and a Windows SDK",
    ),
    mac=provision.Prerequisite(
        name="the Xcode command line tools",
        purpose="Rust's linker",
        present=_gcc_family_present,
        manual="run `xcode-select --install`",
    ),
)


def _cxx_present() -> bool:
    return c_compiler() is not None and any(shutil.which(compiler) is not None for compiler in ("g++", "clang++", "c++"))


# What building DXC from source needs: a C++ compiler too, from the same packages.
_CXX_COMPILER = dataclasses.replace(_COMPILER, purpose="Rust's linker, and building DXC from source", present=_cxx_present)


def _libudev_present() -> bool:
    pkg_config = shutil.which("pkg-config")
    return pkg_config is not None and subprocess.run([pkg_config, "--exists", "libudev"], capture_output=True).returncode == 0


# The gamepad package's desktop backend, gilrs, links libudev on Linux, found through pkg-config at build time (libudev-sys); every native Rust build compiles it, since the dumps and the dev builds link every package.
_LIBUDEV: provision.Prerequisite | None = util.platformswitch(
    linux=provision.Prerequisite(
        name="libudev's development files and pkg-config",
        purpose="the gamepad package's Linux backend (gilrs links libudev)",
        present=_libudev_present,
        packages={"pacman": ("systemd-libs", "pkgconf"), "apt-get": ("libudev-dev", "pkg-config"), "dnf": ("systemd-devel", "pkgconf-pkg-config")},
        manual="install libudev's development files (libudev-dev, systemd-devel) and pkg-config with your package manager",
    ),
    windows=None,
    mac=None,
)


# --- Rust: an existing rustup installs the rust-toolchain.toml pin; with none, rustup itself is provisioned ---


_RUSTUP_INIT_URLS = {
    ("linux", Arch.X64): "https://static.rust-lang.org/rustup/dist/x86_64-unknown-linux-gnu/rustup-init",
    ("linux", Arch.ARM64): "https://static.rust-lang.org/rustup/dist/aarch64-unknown-linux-gnu/rustup-init",
    ("windows", Arch.X64): "https://static.rust-lang.org/rustup/dist/x86_64-pc-windows-msvc/rustup-init.exe",
    ("windows", Arch.ARM64): "https://static.rust-lang.org/rustup/dist/aarch64-pc-windows-msvc/rustup-init.exe",
    ("darwin", Arch.X64): "https://static.rust-lang.org/rustup/dist/x86_64-apple-darwin/rustup-init",
    ("darwin", Arch.ARM64): "https://static.rust-lang.org/rustup/dist/aarch64-apple-darwin/rustup-init",
}


def _user_cargo_bin() -> str:
    # rustup-init honors CARGO_HOME, so we must too or a successful install looks broken afterwards.
    return os.path.join(os.environ.get("CARGO_HOME", os.path.join(os.path.expanduser("~"), ".cargo")), "bin")


def _local_rust_homes(repo: str) -> tuple[str, str]:
    root = os.path.join(provision.local_root(repo), "rust")
    return (os.path.join(root, "rustup"), os.path.join(root, "cargo"))


def _foreign_install(directory: str, what: str) -> str:
    """The refusal of an install of ours made for another architecture, as an emulated Python's run made before the tool asked the machine for its own: an install's path doesn't say what it was for."""
    return f"{directory} holds {what} for another architecture than this machine's ({Arch.current().value}); delete that folder (only the link, if it is one) and re-run"


def _rustup_builds_for_this_machine(rustup: str) -> bool:
    """Whether `rustup` installs toolchains for this machine by default: by the host it says it defaults to, since an x64 rustup can be set to install ARM64 toolchains."""
    if not _emulates_x64():
        return True
    result = subprocess.run([rustup, "show"], cwd=os.path.expanduser("~"), capture_output=True, text=True)
    hosts = [line.removeprefix("Default host: ").strip() for line in result.stdout.splitlines() if line.startswith("Default host: ")]
    if result.returncode != 0 or len(hosts) != 1:
        raise provision.Abort(f"`{rustup} show` named no default host (exit {result.returncode}): {result.stderr.strip()}; the rustup installation looks broken -- reinstall it from https://rustup.rs and re-run")
    return hosts[0].startswith({Arch.X64: "x86_64-", Arch.ARM64: "aarch64-"}[Arch.current()])


def _ensure_cargo(session: provision.Session) -> str:
    """Resolve cargo strictly through rustup -- a distro cargo silently ignores rust-toolchain.toml, which would make the toolchain pin decorative. A rustup the user already has wins (it's the one their IDE sees), and it installs the pinned toolchain into its own root on first cargo use; a local rustup is the fallback, run with RUSTUP_HOME but never CARGO_HOME, so the crate registry and the user's ~/.cargo/config.toml stay in effect."""
    rustup = shutil.which("rustup")
    passed_over = False
    if rustup is None:
        user = os.path.join(_user_cargo_bin(), _exe("rustup"))
        if os.path.exists(user):
            rustup = user
    if rustup is not None and not _rustup_builds_for_this_machine(rustup):
        print(f"The rustup at {rustup} installs toolchains for another architecture than this machine's ({Arch.current().value}); using a separately installed one instead.")
        passed_over = True
        rustup = None
    if rustup is None:
        rustup_home, cargo_home = _local_rust_homes(session.repo)
        local = os.path.join(cargo_home, "bin", _exe("rustup"))
        if not os.path.exists(local):
            # Never over the one passed over, which may sit at the user-wide place.
            if session.installs_user_wide() and not passed_over:
                with session.lock(provision.user_cache_root()):
                    user = os.path.join(_user_cargo_bin(), _exe("rustup"))
                    if not os.path.exists(user):
                        _install_rustup({})
                rustup = user
            else:
                with session.lock(provision.local_root(session.repo)):
                    if not os.path.exists(local):
                        _install_rustup({"RUSTUP_HOME": rustup_home, "CARGO_HOME": cargo_home})
        if rustup is None:
            os.environ["RUSTUP_HOME"] = rustup_home
            # After RUSTUP_HOME is its own: a rustup's default host is in the settings there, and the user's may say another.
            if not _rustup_builds_for_this_machine(local):
                raise provision.Abort(_foreign_install(os.path.dirname(rustup_home), "Rust"))
            rustup = local
    # cargo launches rustc (and rustfmt, clippy-driver) by name, so the proxies' dir must be on PATH, ahead of a rustup passed over; a provisioned rustup, local or user-wide, isn't there until the user adds it.
    if shutil.which("rustup") is None or passed_over:
        _prepend_path(os.path.dirname(rustup))
    # Prefer the cargo proxy next to rustup (distro rustup packages keep their proxies outside ~/.cargo); fall back to the standard user location.
    for candidate in [os.path.join(os.path.dirname(rustup), _exe("cargo")), os.path.join(_user_cargo_bin(), _exe("cargo"))]:
        if os.path.exists(candidate):
            return candidate
    raise provision.Abort(f"found rustup at {rustup} but no cargo proxy next to it or in {_user_cargo_bin()}; the rustup installation looks broken -- reinstall it from https://rustup.rs and re-run")


def _install_rustup(homes: dict[str, str]) -> None:
    url = _RUSTUP_INIT_URLS.get(provision.platform_key())
    if url is None:
        raise provision.Abort(f"no rustup-init download is known for {provision.platform_name()}; install rustup from https://rustup.rs and re-run")
    where = homes.get("CARGO_HOME", "~/.cargo and ~/.rustup")
    print(f"rustup not found; installing it into {where}.")
    env = dict(os.environ)
    env.update(homes)
    tmp = tempfile.mkdtemp()
    try:
        installer = os.path.join(tmp, os.path.basename(url))
        provision.download(url, installer)
        os.chmod(installer, os.stat(installer).st_mode | stat.S_IXUSR)
        # No default toolchain: rustup installs the rust-toolchain.toml pin (with its components/targets) on first cargo use, and any other would be a wasted multi-hundred-MB download. Minimal profile: rustc/cargo/std only.
        util.run([installer, "-y", "--no-modify-path", "--profile", "minimal", "--default-toolchain", "none"], env=env)
        provision.remove_ran_program(installer)
    except BaseException:
        # The error on its way out is the one to report, not a cleanup refused for the program it may leave held.
        shutil.rmtree(tmp, ignore_errors=True)
        raise
    os.rmdir(tmp)


def _rustup_add(session: provision.Session, cargo: str, sysroot: str, arguments: list[str], present: Callable[[], bool]) -> None:
    """`rustup <arguments>` on the pinned toolchain, unless what it adds is `present`. rustup installs into the toolchain every checkout's cargo uses; the lock of the install root that holds the toolchain (a local rustup's, or the user-wide one for the user's rustup, which every worktree shares) keeps two tool runs from adding to it at once."""
    # The rustup beside the cargo proxy _ensure_cargo returned; cwd src/, so it lands in the rust-toolchain.toml pin.
    rustup = os.path.join(os.path.dirname(cargo), _exe("rustup"))
    with session.lock(_install_root_of(session, sysroot)):
        if not present():
            util.run([rustup, *arguments], cwd=os.path.join(session.repo, "src"))


def _ensure_rust_target(session: provision.Session, cargo: str, triple: str) -> None:
    """The pinned toolchain's std for `triple`, added on first use: for a target not in rust-toolchain.toml, whose every target every machine downloads."""
    try:
        sysroot = rustc.sysroot(cargo)
    except rustc.RustcError as error:
        raise provision.Abort(str(error))
    std = os.path.join(sysroot, "lib", "rustlib", triple, "lib")
    if os.path.isdir(std):
        return
    _rustup_add(session, cargo, sysroot, ["target", "add", triple], lambda: os.path.isdir(std))
    if not os.path.isdir(std):
        raise provision.Abort(f"rustup added {triple}, but {std} is missing; the toolchain's layout differs from what tools/lib/toolchains.py expects")


def _ensure_llvm_tools(session: provision.Session, cargo: str) -> str:
    """The pinned toolchain's llvm-tools bin dir, adding the component on first use."""
    try:
        sysroot = rustc.sysroot(cargo)
        bin_dir = os.path.join(sysroot, "lib", "rustlib", rustc.host_triple(cargo), "bin")
    except rustc.RustcError as error:
        raise provision.Abort(str(error))
    tools = [os.path.join(bin_dir, _exe(name)) for name in ("llvm-profdata", "llvm-cov")]
    if all(os.path.exists(tool) for tool in tools):
        return bin_dir
    _rustup_add(session, cargo, sysroot, ["component", "add", "llvm-tools"], lambda: all(os.path.exists(tool) for tool in tools))
    missing = [tool for tool in tools if not os.path.exists(tool)]
    if missing:
        raise provision.Abort(f"rustup added llvm-tools, but {', '.join(missing)} is missing; the component's layout differs from what tools/lib/toolchains.py expects")
    return bin_dir


# --- ReportGenerator (the coverage report's renderer) ---


# Renders the coverage report (tools/lib/coverage.py). One zip for every platform: it holds a framework-dependent build per .NET version, run with the engine's dotnet. Bumping: pick a release at least two weeks old from https://github.com/danielpalme/ReportGenerator/releases, update the version and the digest GitHub lists for the zip, and keep the probe's framework the one global.json's SDK runs.
_REPORTGENERATOR_VERSION = "5.6.1"
_REPORTGENERATOR_SHA256 = "cd96a09d03ce9a56b86539e33a86b50e13a2c6d3ff7e1574219aabf382da02e9"
_REPORTGENERATOR_ASSET = provision.Asset(url=f"https://github.com/danielpalme/ReportGenerator/releases/download/v{_REPORTGENERATOR_VERSION}/ReportGenerator_{_REPORTGENERATOR_VERSION}.zip", probe=os.path.join("net11.0", "ReportGenerator.dll"))
REPORTGENERATOR = provision.Artifact(
    name="reportgenerator",
    version=_REPORTGENERATOR_VERSION,
    assets={key: _REPORTGENERATOR_ASSET for key in (("linux", Arch.X64), ("linux", Arch.ARM64), ("windows", Arch.X64), ("windows", Arch.ARM64), ("darwin", Arch.X64), ("darwin", Arch.ARM64))},
    unsupported="ReportGenerator is platform-independent; this platform's key is missing from the table.",
    sha256=lambda url: _REPORTGENERATOR_SHA256,
)


# --- coverlet's command-line tool (C# coverage of a running app) ---


# Collects the C# coverage of the test projects' runs (tools/lib/coverageruns.py), as coverlet.MTP does of the test suites. One package for every platform, run with the engine's dotnet, which rolls its newest framework build forward. In lockstep with coverlet.MTP (src/Buckminster.Tests.props), so both count a line alike. Bumping: update both, and the digest to the new package's sha256.
_COVERLET_VERSION = "10.1.1"
_COVERLET_SHA256 = "8b24ba7e593aa85e155a016460af950cab5af3e434b6b6f979516923afad7f54"
_COVERLET_ASSET = provision.Asset(url=f"https://api.nuget.org/v3-flatcontainer/coverlet.console/{_COVERLET_VERSION}/coverlet.console.{_COVERLET_VERSION}.nupkg", probe=os.path.join("tools", "net10.0", "any", "coverlet.console.dll"))
COVERLET = provision.Artifact(
    name="coverlet",
    version=_COVERLET_VERSION,
    assets={key: _COVERLET_ASSET for key in (("linux", Arch.X64), ("linux", Arch.ARM64), ("windows", Arch.X64), ("windows", Arch.ARM64), ("darwin", Arch.X64), ("darwin", Arch.ARM64))},
    unsupported="coverlet is platform-independent; this platform's key is missing from the table.",
    sha256=lambda url: _COVERLET_SHA256,
)


# --- GPU validation's layers (lib/gpuvalidation.py) ---

_VULKAN_LAYER_MANIFEST = "VkLayer_khronos_validation.json"


def _graphics_tools_present() -> bool:
    return os.path.exists(os.path.join(os.environ.get("SystemRoot", r"C:\Windows"), "System32", "d3d12SDKLayers.dll"))


_GRAPHICS_TOOLS_CAPABILITY = "Tools.Graphics.DirectX~~~~0.0.1.0"

_GPU_VALIDATION_PREREQUISITES: list[provision.Prerequisite] = util.platformswitch(
    linux=[],
    # D3D12's debug layer ships only as this optional Windows feature; DISM needs an administrator's shell.
    windows=[provision.Prerequisite(name="Windows' Graphics Tools", purpose="GPU validation on D3D12 (its debug layer, d3d12SDKLayers.dll)", present=_graphics_tools_present, command=lambda _manager: ["dism", "/online", "/add-capability", f"/capabilityname:{_GRAPHICS_TOOLS_CAPABILITY}"], manual=f"in an administrator's shell, run `dism /online /add-capability /capabilityname:{_GRAPHICS_TOOLS_CAPABILITY}` (or Settings > Optional features > Graphics Tools)")],
    mac=[],
)

# Khronos publishes no pinnable desktop build of the layer (only a moving nightly). On x64 Linux it comes out of LunarG's SDK tarball, pruned to the library and the manifest beside it, which names the library by a relative path. Everywhere else it's conda-forge's build of the same version, since LunarG has no SDK for ARM64 Linux, and on Windows only installers, which run unattended only by accepting their license. Never the distro's package, since no tool prerequisite may need sudo (owner, 2026-12-20). A bump waits until both have the version, and takes the packages and sha256s conda-forge lists for it.
_VULKAN_SDK_VERSION = "1.4.370.0"
_VULKAN_SDK_LINUX = f"https://sdk.lunarg.com/sdk/download/{_VULKAN_SDK_VERSION}/linux/vulkansdk-linux-x86_64-{_VULKAN_SDK_VERSION}.tar.xz"
# conda-forge's x64 Linux build would need GCC 14's C++ runtime, as its ARM64 one does, which Ubuntu 22.04 lacks. The Windows ones need the Visual C++ runtime at 14.44 or newer, which comes with Visual Studio 2022 17.14 or its Build Tools.
_VULKAN_LAYER_CONDA = "https://conda.anaconda.org/conda-forge"
_VULKAN_LAYER_WINDOWS_X64 = f"{_VULKAN_LAYER_CONDA}/win-64/vulkan-validation-layers-{_VULKAN_SDK_VERSION}-h18f690b_0.conda"
_VULKAN_LAYER_WINDOWS_ARM64 = f"{_VULKAN_LAYER_CONDA}/win-arm64/vulkan-validation-layers-{_VULKAN_SDK_VERSION}-h83097b7_0.conda"
_VULKAN_LAYER_SHA256 = {
    _VULKAN_SDK_LINUX: "bb620dd5874ca198e07aebaff9a5824af6dc15074927dc93c43dc525bf42fdc4",
    _VULKAN_LAYER_WINDOWS_X64: "38f487ac734fa86b0f0a3c2917e64dce16a19b7fb047dcbab39af990fad9fec1",
    _VULKAN_LAYER_WINDOWS_ARM64: "f4495f8e0356eaa22c3779194dae514ca2fcdbec70a3ffe1a6d4e91c6a841307",
}
_VULKAN_LAYER_LINUX_MANIFEST_DIR = f"{_VULKAN_SDK_VERSION}/x86_64/share/vulkan/explicit_layer.d"


def _finish_conda_layer(install: str) -> None:
    """Points the layer's manifest at the library beside it: conda's names it bare, for an environment on the library search path."""
    path = os.path.join(install, "share", "vulkan", "explicit_layer.d", _VULKAN_LAYER_MANIFEST)
    library = os.path.join(install, "lib", "libVkLayer_khronos_validation.so")
    if not os.path.isfile(library):
        raise provision.Abort(f"conda-forge's Vulkan validation layer in {install} has no {os.path.relpath(library, install)}; its lock in {softvulkan.LOCK_DIR} is out of date")
    with open(path, encoding="utf-8") as handle:
        manifest = json.load(handle)
    manifest["layer"]["library_path"] = os.path.relpath(library, os.path.dirname(path))
    # Replaced, not written through: conda hard-links its files to its package cache.
    os.remove(path)
    with open(path, "w", encoding="utf-8") as handle:
        json.dump(manifest, handle, indent=4)


def _windows_layer(url: str) -> provision.Asset:
    return provision.Asset(url=url, probe=os.path.join("Library", "bin", _VULKAN_LAYER_MANIFEST), keep=(f"Library/bin/{_VULKAN_LAYER_MANIFEST}", "Library/bin/VkLayer_khronos_validation.dll"))


_VULKAN_LAYER = provision.Artifact(
    # Its own folder on Windows, where older checkouts install LunarG's build of this version as vulkan-validation-layer: checkouts share the install root, so under one name each would keep replacing the other's. Only x64 has that conflict; ARM64 shares the name for one Windows layout. The next version bump can go back to one name for all.
    name="vulkan-validation-layer-conda" if sys.platform.startswith("win") else "vulkan-validation-layer",
    version=_VULKAN_SDK_VERSION,
    assets={
        ("linux", Arch.X64): provision.Asset(
            url=_VULKAN_SDK_LINUX,
            probe=os.path.join(*_VULKAN_LAYER_LINUX_MANIFEST_DIR.split("/"), _VULKAN_LAYER_MANIFEST),
            keep=(f"{_VULKAN_LAYER_LINUX_MANIFEST_DIR}/{_VULKAN_LAYER_MANIFEST}", f"{_VULKAN_SDK_VERSION}/x86_64/lib/libVkLayer_khronos_validation.so"),
        ),
        # Its one package needs no linking, so an Asset with the same finish would do as well as micromamba.
        ("linux", Arch.ARM64): provision.CondaLock(
            lock=os.path.join(util.repo_root(), softvulkan.LOCK_DIR, "vulkan-layer-linux-aarch64.txt"),
            installer=softvulkan.MICROMAMBA,
            installer_executable=softvulkan.MICROMAMBA_EXECUTABLE,
            finish=_finish_conda_layer,
            probe=os.path.join("share", "vulkan", "explicit_layer.d", _VULKAN_LAYER_MANIFEST),
        ),
        ("windows", Arch.X64): _windows_layer(_VULKAN_LAYER_WINDOWS_X64),
        ("windows", Arch.ARM64): _windows_layer(_VULKAN_LAYER_WINDOWS_ARM64),
    },
    unsupported="Install a Vulkan SDK (https://vulkan.lunarg.com/sdk/home) and set VULKAN_SDK, or run with --gpu-validation off.",
    sha256=_VULKAN_LAYER_SHA256.__getitem__,
)


def _sdk_layer_loads_here(layer_dir: str) -> bool:
    """Whether an installed SDK's layer is this machine's: on ARM64 Windows an x64 SDK's isn't, and no ARM64 process can load it."""
    library = os.path.join(layer_dir, "VkLayer_khronos_validation.dll")
    return not sys.platform.startswith("win") or (os.path.isfile(library) and _built_for_this_machine(library))


def _ensure_vulkan_layer(session: provision.Session) -> str:
    """The dir VK_ADD_LAYER_PATH points at, or "" where there's no Vulkan to validate (macOS): an installed Vulkan SDK's layer dir (VULKAN_SDK), else the pinned one's."""
    if sys.platform.startswith("darwin"):
        return ""
    sdk_layer_dir = os.path.join("Bin") if sys.platform.startswith("win") else os.path.join("share", "vulkan", "explicit_layer.d")
    sdk = os.environ.get("VULKAN_SDK")
    if sdk and os.path.exists(os.path.join(sdk, sdk_layer_dir, _VULKAN_LAYER_MANIFEST)) and _sdk_layer_loads_here(os.path.join(sdk, sdk_layer_dir)):
        return os.path.join(sdk, sdk_layer_dir)
    installed = provision.resolve_artifact(session, _VULKAN_LAYER)
    return os.path.dirname(os.path.join(installed, provision.artifact_asset(_VULKAN_LAYER).probe))


# --- .NET SDK and its wasm-tools workload (the pin lives in global.json; its sdk.paths lets a bare dotnet find .tools/dotnet) ---


# The emscripten the repo is verified against (docs/wasm-toolchain.md's matched set). A drift tripwire only; real verification is always link-and-run.
_EMSCRIPTEN_PIN = "6.0.2"
# The deepest path the wasm workload unpacks below an SDK root (175 characters in the 6.0.2 packs on linux-x64, a node module inside the emscripten pack), plus headroom, for the Windows MAX_PATH check.
_DOTNET_DEEPEST_RELATIVE = 190


def _dotnet_satisfies(dotnet: str) -> bool:
    # `dotnet --version` at the repo root applies global.json (and its sdk.paths) and fails when unsatisfiable, so rollForward is never reimplemented here.
    try:
        result = subprocess.run([dotnet, "--version"], cwd=util.repo_root(), capture_output=True, timeout=120)
    except (subprocess.TimeoutExpired, OSError) as error:
        print(f"Passing over {dotnet}: `dotnet --version` failed ({error}).")
        return False
    return result.returncode == 0


def _has_workload(dotnet: str, workload: str) -> bool:
    try:
        result = util.run_console_text([dotnet, "workload", "list"], cwd=util.repo_root(), timeout=120)
    except (subprocess.TimeoutExpired, OSError) as error:
        raise provision.Abort(f"`{dotnet} workload list` failed ({error}); cannot verify the {workload} workload")
    if result.returncode != 0:
        raise provision.Abort(f"`{dotnet} workload list` failed; cannot verify the {workload} workload. Check the .NET SDK installation.")
    # Whole-token match: "wasm-tools-net8"/"-net9" are distinct down-level workload IDs and must not satisfy this check.
    return re.search(rf"^{re.escape(workload)}(\s|$)", result.stdout, re.MULTILINE) is not None


def _has_wasm_workload(dotnet: str) -> bool:
    return _has_workload(dotnet, "wasm-tools")


def _sdk_root(dotnet: str) -> str:
    return os.path.dirname(os.path.realpath(dotnet))


def _install_root_of(session: provision.Session, path: str) -> str:
    """The install root whose lock guards installs into `path`: the local root for anything under it, the user cache root otherwise (~/.dotnet, a system SDK getting its workload, the user's rustup), so lock files only ever land in directories the tool owns."""
    local = provision.local_root(session.repo)
    return local if util.is_under(path, local) else provision.user_cache_root()


def _ensure_dotnet(session: provision.Session) -> str:
    """Resolve a .NET SDK that satisfies global.json and has the wasm-tools workload. Probe order mirrors global.json's sdk.paths, so the SDK the tool uses is the one a bare dotnet and IDEs resolve: .tools/dotnet, then ~/.dotnet (linked in as .tools/dotnet when chosen), then PATH. An SDK lacking the workload gets it when its root is writable; a root-owned one is passed over for a local SDK rather than a sudo prompt."""
    local_dir = os.path.join(provision.local_root(session.repo), "dotnet")
    user_dir = os.path.join(os.path.expanduser("~"), ".dotnet")
    candidates = [os.path.join(local_dir, _exe("dotnet")), os.path.join(user_dir, _exe("dotnet"))]
    on_path = shutil.which("dotnet")
    if on_path is not None:
        candidates.append(on_path)
    seen: set[str] = set()
    chosen: str | None = None
    for candidate in candidates:
        if not os.path.exists(candidate) or os.path.realpath(candidate) in seen:
            continue
        seen.add(os.path.realpath(candidate))
        if not _built_for_this_machine(candidate):
            print(f"Passing over {candidate}: it is built for another architecture than this machine's ({Arch.current().value}).")
            continue
        if not _dotnet_satisfies(candidate):
            continue
        if _has_wasm_workload(candidate):
            chosen = candidate
            break
        if provision.writable_dir(_sdk_root(candidate)):
            _install_wasm_workload(session, candidate)
            chosen = candidate
            break
        print(f"The .NET SDK at {_sdk_root(candidate)} satisfies global.json but lacks the wasm-tools workload, and installing it there needs admin rights; using a separately installed SDK instead.")
    if chosen is None:
        user = os.path.join(user_dir, _exe("dotnet"))
        # Never over a user's own SDK for another architecture, which was passed over above.
        target = user_dir if session.installs_user_wide() and not (os.path.exists(user) and not _built_for_this_machine(user)) else local_dir
        chosen = os.path.join(target, _exe("dotnet"))
        if os.path.exists(chosen) and not _built_for_this_machine(chosen):
            raise provision.Abort(_foreign_install(target, "a .NET SDK"))
        with session.lock(_install_root_of(session, target)):
            if not (os.path.exists(chosen) and _dotnet_satisfies(chosen)):
                _install_dotnet(target)
            if not _dotnet_satisfies(chosen):
                raise provision.Abort(f"installed a .NET SDK into {target} but it still doesn't satisfy global.json; check the installer output above")
            if not _has_wasm_workload(chosen):
                _install_wasm_workload(session, chosen)
    root = _sdk_root(chosen)
    if os.path.normcase(root) == os.path.normcase(os.path.realpath(user_dir)) and not os.path.lexists(local_dir):
        # sdk.paths can't name ~/.dotnet (global.json is shared, the home dir isn't), so the link is how a bare dotnet finds it.
        os.makedirs(os.path.dirname(local_dir), exist_ok=True)
        provision.link_dir(local_dir, user_dir)
    on_path_now = shutil.which("dotnet")
    if on_path_now is None or os.path.normcase(_sdk_root(on_path_now)) != os.path.normcase(root):
        # Not the PATH dotnet: apphost-launched children (the test executables) find their runtime through DOTNET_ROOT, and children that call plain `dotnet` must reach this SDK too.
        os.environ["DOTNET_ROOT"] = root
        _prepend_path(root)
    _warn_on_emscripten_drift(chosen)
    return chosen


def _install_dotnet(target: str) -> None:
    if util.platformswitch(linux=False, windows=True, mac=False):
        provision.check_windows_path_room(target, _DOTNET_DEEPEST_RELATIVE)
    channel = dotnet_channel(_read_text(os.path.join(util.repo_root(), "global.json")))
    print(f"No .NET SDK satisfying global.json (with the wasm-tools workload) found; installing the newest {channel} SDK into {target}.")
    with tempfile.TemporaryDirectory() as tmp:
        if util.platformswitch(linux=False, windows=True, mac=False):
            script = os.path.join(tmp, "dotnet-install.ps1")
            provision.download("https://dot.net/v1/dotnet-install.ps1", script)
            util.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Channel", channel, "-InstallDir", target])
        else:
            script = os.path.join(tmp, "dotnet-install.sh")
            provision.download("https://dot.net/v1/dotnet-install.sh", script)
            util.run(["bash", script, "--channel", channel, "--install-dir", target])


def dotnet_channel(global_json: str) -> str:
    """The dotnet-install channel for global.json's pin: its feature band (10.0.100 -> 10.0.1xx), so the install is the band's newest patch, as rollForward latestPatch would pick, rather than the exact (oldest) version --jsonfile installs."""
    sdk = json.loads(global_json)["sdk"]
    if sdk.get("rollForward") != "latestPatch":
        raise provision.Abort(f"global.json's rollForward is {sdk.get('rollForward')!r}; the SDK install channel (tools/lib/toolchains.py dotnet_channel) only knows latestPatch")
    major, minor, patch = str(sdk["version"]).split(".")
    return f"{major}.{minor}.{patch[0]}xx"


def _install_wasm_workload(session: provision.Session, dotnet: str) -> None:
    root = _sdk_root(dotnet)
    with session.lock(_install_root_of(session, root)):
        if _has_wasm_workload(dotnet):
            return
        print(f"wasm-tools workload not installed; installing it into the SDK at {root}.")
        util.run([dotnet, "workload", "install", "wasm-tools"], cwd=util.repo_root())


def _ensure_android_workload(session: provision.Session, dotnet: str) -> None:
    """.NET's android workload, in the SDK already chosen, beside the wasm one."""
    if _has_workload(dotnet, "android"):
        return
    root = _sdk_root(dotnet)
    if not provision.writable_dir(root):
        raise provision.Abort(f"building for Android needs .NET's android workload, and installing it into the SDK at {root} needs admin rights; run `{dotnet} workload install android --skip-manifest-update` there as its owner")
    with session.lock(_install_root_of(session, root)):
        if _has_workload(dotnet, "android"):
            return
        print(f"android workload not installed; installing it into the SDK at {root}, about 3.3 GB.")
        # Without the flag it may take newer manifests, and with them other versions of the wasm workload and its Emscripten.
        util.run([dotnet, "workload", "install", "android", "--skip-manifest-update"], cwd=util.repo_root())


def emsdk_env(dotnet: str) -> dict[str, str]:
    """Environment for cargo invocations that link wasm executables: the workload's emscripten, configured exactly as BrowserWasmApp.targets does (the pack's config is entirely env-var-driven), never a stray emsdk. Deliberate node split: emcc's internals run on the Node pack's node, while the test runner is PATH node, the wasm-desktop target's engine, so the Node pack stays off PATH."""
    packs = os.path.join(_sdk_root(dotnet), "packs")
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


def emscripten_notices(dotnet: str) -> notices.Component:
    """The notices of what Emscripten compiles into a web build: its own LICENSE and every license file of the C and C++ libraries it ships under system/lib, a superset of what a link pulls in."""
    sdk_pack = _emscripten_pack_dir(os.path.join(_sdk_root(dotnet), "packs"), "Sdk", _dotnet_rid(), _dotnet_major(dotnet))
    root = os.path.join(sdk_pack, "tools", "emscripten")
    system_lib = os.path.join("system", "lib")
    files = ["LICENSE", *[os.path.join(system_lib, name) for name in notices.tree_license_files(os.path.join(root, system_lib))]]
    return notices.files_component(f"Emscripten {_EMSCRIPTEN_PIN} (its C and C++ libraries, compiled into the web build)", root, files)


def _dotnet_major(dotnet: str) -> int:
    try:
        result = util.run_console_text([dotnet, "--version"], cwd=util.repo_root(), timeout=120)
    except (subprocess.TimeoutExpired, OSError):
        result = None
    if result is None or result.returncode != 0:
        print("--------")
        print(f"Error: `{dotnet} --version` failed; cannot determine the SDK major version for emscripten pack selection.")
        sys.exit(1)
    return int(result.stdout.strip().split(".")[0])


def _dotnet_rid() -> str:
    return f"{util.platformswitch(linux='linux', windows='win', mac='osx')}-{Arch.current().value}"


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
    packs = os.path.join(_sdk_root(dotnet), "packs")
    if not os.path.isdir(packs):
        return
    found: list[str] = []
    for name in os.listdir(packs):
        if name.startswith("Microsoft.NET.Runtime.Emscripten.") and ".Sdk" in name:
            found.append(name.removeprefix("Microsoft.NET.Runtime.Emscripten.").split(".Sdk")[0])
    if found and _EMSCRIPTEN_PIN not in found:
        print(f"Warning: the SDK's emscripten pack(s) {sorted(set(found))} differ from the verified pin {_EMSCRIPTEN_PIN}; run the re-verification checklist in docs/wasm-toolchain.md.")


# --- wgpu-native (the pin lives in src/webgpu-sys/wgpu-native-version) ---


_WGPU_HEADERS = ["webgpu.h", "wgpu.h"]
WGPU_NATIVE_OVERRIDE = "BUCKMINSTER_WGPU_NATIVE"


def _wgpu_native_pin() -> str:
    with open(os.path.join(util.repo_root(), "src", "webgpu-sys", "wgpu-native-version"), "r", encoding="utf-8") as handle:
        return handle.read().strip()


def wgpu_native_artifact() -> provision.Artifact:
    tag = _wgpu_native_pin()
    # Release assets only (debug archives are for debugging wgpu itself); windows is the msvc build because the MSVC install floor makes a -pc-windows-msvc triple the host's. The probe is lib/: webgpu-sys's build.rs links from it.
    names = {
        ("linux", Arch.X64): "wgpu-linux-x86_64-release.zip",
        ("linux", Arch.ARM64): "wgpu-linux-aarch64-release.zip",
        ("windows", Arch.X64): "wgpu-windows-x86_64-msvc-release.zip",
        ("windows", Arch.ARM64): "wgpu-windows-aarch64-msvc-release.zip",
        ("darwin", Arch.X64): "wgpu-macos-x86_64-release.zip",
        ("darwin", Arch.ARM64): "wgpu-macos-aarch64-release.zip",
    }
    return provision.Artifact(
        name="wgpu-native",
        version=tag,
        assets={key: provision.Asset(url=f"https://github.com/gfx-rs/wgpu-native/releases/download/{tag}/{name}", probe="lib") for key, name in names.items()},
        unsupported=f"Download the matching archive for {tag} from https://github.com/gfx-rs/wgpu-native/releases, extract it, and point {WGPU_NATIVE_OVERRIDE} at the extracted directory.",
    )


def wgpu_native_ios_simulator_artifact() -> provision.Artifact:
    """The same release's build for the iOS Simulator, an install of its own beside the desktop's, whose library has the same name on a Mac."""
    tag = _wgpu_native_pin()
    asset = provision.Asset(url=f"https://github.com/gfx-rs/wgpu-native/releases/download/{tag}/wgpu-ios-aarch64-simulator-release.zip", probe="lib", finish=_relocatable_wgpu_native)
    return provision.Artifact(name="wgpu-native-ios-simulator", version=tag, assets={("darwin", Arch.ARM64): asset}, unsupported="The iOS Simulator builds only on a Mac with Apple silicon.")


def wgpu_native_android_artifact(processor: androidprocessor.Processor) -> provision.Artifact:
    """The same release's build for Android on `processor`, an install of its own, as the simulator's is."""
    tag = _wgpu_native_pin()
    asset = provision.Asset(url=f"https://github.com/gfx-rs/wgpu-native/releases/download/{tag}/wgpu-android-{processor.arch}-release.zip", probe="lib")
    return provision.Artifact(name=f"wgpu-native-android-{processor.arch}", version=tag, assets={("linux", Arch.X64): asset}, unsupported=androidsdk.LINUX_ONLY)


def _relocatable_wgpu_native(install: str) -> None:
    """The release's library names itself by its path on the machine that built it, which everything linking it would then load it from; named by rpath instead, each says where it is. Changing a library breaks its signature, without which the simulator won't load it, so it is signed again, ad hoc."""
    library = os.path.join(install, "lib", "libwgpu_native.dylib")
    for command in (["install_name_tool", "-id", "@rpath/libwgpu_native.dylib", library], ["codesign", "--sign", "-", "--force", library]):
        completed = subprocess.run(command, capture_output=True, text=True)
        if completed.returncode != 0:
            raise provision.Abort(f"`{' '.join(command)}` failed with exit code {completed.returncode}: {completed.stderr.strip()}")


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


def _ensure_wgpu_native(session: provision.Session) -> str:
    """Resolve the wgpu-native prebuilt (the desktop WebGPU provider the RLL links against). Headers are re-verified against the vendored copies on every resolution, so the lockstep rule (PLAN.md, "webgpu.h divergence") never depends on a warm cache."""
    override = os.environ.get(WGPU_NATIVE_OVERRIDE)
    if override is not None:
        # The override exists for testing custom wgpu-native builds, so header drift only warns here, but loudly.
        mismatched = _wgpu_header_mismatches(override)
        if mismatched:
            print(f"Warning: {WGPU_NATIVE_OVERRIDE}={override} ships {', '.join(mismatched)} differing from (or missing against) src/webgpu-sys/vendor; the committed bindings were generated from the vendored headers and may not match this library's ABI.")
        return override
    return _checked_wgpu_native(session, wgpu_native_artifact())


def _checked_wgpu_native(session: provision.Session, artifact: provision.Artifact) -> str:
    dest = provision.resolve_artifact(session, artifact)
    # The other downloads' probes differ by architecture or run emulated; this one's library is named alike in both and would fail the link instead.
    if _emulates_x64() and not _built_for_this_machine(os.path.join(dest, "lib", "wgpu_native.dll")):
        raise provision.Abort(_foreign_install(dest, "wgpu-native"))
    mismatched = _wgpu_header_mismatches(dest)
    if mismatched:
        raise provision.Abort(f"the wgpu-native artifact at {dest} ships {', '.join(mismatched)} differing from src/webgpu-sys/vendor. The vendored headers, the committed bindings, and the wgpu-native pin move in lockstep or not at all: after bumping src/webgpu-sys/wgpu-native-version, re-copy both headers from the new release archive and run ./tool.bat webgpu-bindgen (src/webgpu-sys/vendor/VERSION.txt has the steps).")
    return dest


def find_wgpu_native() -> str:
    """The wgpu-native install a build step uses, found without installing: the tool entry point already resolved it, and the build runs in a separate process."""
    override = os.environ.get(WGPU_NATIVE_OVERRIDE)
    if override is not None:
        return override
    repo = util.repo_root()
    found = provision.find_artifact(wgpu_native_artifact(), [provision.local_root(repo), provision.user_cache_root()])
    if found is None:
        raise RuntimeError("wgpu-native is not provisioned; run builds via ./tool.bat, which provisions it first")
    return found


def find_wgpu_native_ios_simulator() -> str:
    """find_wgpu_native for the iOS Simulator's build."""
    found = provision.find_artifact(wgpu_native_ios_simulator_artifact(), [provision.local_root(util.repo_root()), provision.user_cache_root()])
    if found is None:
        raise RuntimeError("wgpu-native's iOS Simulator build is not provisioned; run builds via ./tool.bat, which provisions it first")
    return found


def find_wgpu_native_android(processor: androidprocessor.Processor) -> str:
    """find_wgpu_native for Android on `processor`."""
    found = provision.find_artifact(wgpu_native_android_artifact(processor), [provision.local_root(util.repo_root()), provision.user_cache_root()])
    if found is None:
        raise RuntimeError(f"wgpu-native's Android build for {processor.arch} is not provisioned; run builds via ./tool.bat, which provisions it first")
    return found


def wgpu_native_notices(triple: str) -> notices.Component:
    """The committed notices of the pinned wgpu-native release for `triple`, the library a desktop build copies beside the game."""
    if os.environ.get(WGPU_NATIVE_OVERRIDE) is not None:
        print(f"Warning: {WGPU_NATIVE_OVERRIDE} points the build at a wgpu-native of your own; the notices describe the {_wgpu_native_pin()} release, not that build.")
    return notices.wgpu_native_component(_wgpu_native_pin(), triple)


# --- The JDK (Android's build tools run on it) ---


# Eclipse Temurin, OpenJDK's most used build: never the machine's own Java, whose version .NET's android workload may refuse. Bumping: the newest 21 at https://adoptium.net/temurin/releases, whose page lists the checksum, then rerun the Android rows.
_JDK_VERSION = "21.0.13.1+2"
_JDK_SHA256 = "bb8a93f9ae6e7a693b2b721e85dbeff26ae1a77447985a8d7afcdd9c7cf6222e"
_JDK_TOP = f"jdk-{_JDK_VERSION}"
_JDK_ARCHIVE = f"OpenJDK21U-jdk_x64_linux_hotspot_{_JDK_VERSION.replace('+', '_')}.tar.gz"
_JDK = provision.Artifact(
    name="jdk",
    version=_JDK_VERSION,
    assets={("linux", Arch.X64): provision.Asset(url=f"https://github.com/adoptium/temurin21-binaries/releases/download/{_JDK_TOP.replace('+', '%2B')}/{_JDK_ARCHIVE}", probe=os.path.join(_JDK_TOP, "bin", "javac"))},
    unsupported=androidsdk.LINUX_ONLY,
    sha256=lambda url: _JDK_SHA256,
)


# --- The iOS Simulator (Xcode's) ---


def _simulator_usable() -> bool:
    # Imported here: only what runs in the simulator needs its driver loaded.
    from lib import simulator
    try:
        return simulator.usable()
    except simulator.SimulatorError as error:
        raise provision.Abort(f"couldn't tell which simulators this Mac can run: {error}") from error


_SIMULATOR = provision.Prerequisite(
    name="Xcode with an iOS Simulator runtime that can run an iPhone 17",
    purpose="running the engine in the iOS Simulator",
    present=_simulator_usable,
    manual="install Xcode 26 or newer from the App Store, open it once to accept its license, set DEVELOPER_DIR=/Applications/Xcode.app/Contents/Developer unless xcode-select already names it, and add the runtime with `xcodebuild -downloadPlatform iOS`",
)


# --- Safari (the system's: macOS ships it, and nothing installs or pins another) ---


_SAFARIDRIVER = "/usr/bin/safaridriver"


def _ensure_safaridriver() -> str:
    if not os.path.isfile(_SAFARIDRIVER):
        raise provision.Abort(f"{_SAFARIDRIVER} is missing; it ships with Safari, which macOS includes: reinstall or update Safari")
    return _SAFARIDRIVER


# Set once a run has found safaridriver enabled, so the processes it starts (test-all's row children, which resolve their toolchains again) don't each open Safari to find out.
_SAFARIDRIVER_ENABLED_ENV = "BUCKMINSTER_SAFARIDRIVER_ENABLED"


def _safaridriver_enabled() -> bool:
    """Whether safaridriver may start sessions, which `safaridriver --enable` grants once per machine: found by opening a session, since the grant leaves nothing to read, once per run."""
    if os.environ.get(_SAFARIDRIVER_ENABLED_ENV) == "1":
        return True
    # Imported here: the driver's module is the browser cells', and nothing else that provisions needs it loaded.
    from lib import wasmbrowsersafari
    try:
        enabled = wasmbrowsersafari.automation_enabled(_SAFARIDRIVER)
    except (RuntimeError, OSError) as error:
        raise provision.Abort(f"couldn't tell whether safaridriver is enabled: {error}") from error
    if enabled:
        os.environ[_SAFARIDRIVER_ENABLED_ENV] = "1"
    return enabled


def _in_virtual_machine() -> bool:
    """Whether this Mac is a virtual machine, as WebKit tells (kern.hv_vmm_present), where it turns WebGPU off unless told otherwise."""
    completed = subprocess.run(["sysctl", "-n", "kern.hv_vmm_present"], capture_output=True, text=True)
    if completed.returncode != 0 or completed.stdout.strip() not in ("0", "1"):
        raise provision.Abort(f"couldn't tell whether this Mac is a virtual machine (sysctl kern.hv_vmm_present: {completed.stdout.strip()} {completed.stderr.strip()})")
    return completed.stdout.strip() == "1"


# The user default WebKit reads before giving a page WebGPU in a virtual machine, a global one since Safari's processes read it there (WAITING.md "Safari: WebGPU off in virtual machines").
_WEBGPU_ON_VMS = "WebKitAllowWebGPUOnVMs"


def _webgpu_allowed_on_vms() -> bool:
    if not _in_virtual_machine():
        return True
    completed = subprocess.run(["defaults", "read", "-g", _WEBGPU_ON_VMS], capture_output=True, text=True)
    return completed.returncode == 0 and completed.stdout.strip() == "1"


_SAFARI_PREREQUISITES = [
    provision.Prerequisite(
        name="safaridriver's automation",
        purpose="driving Safari for the Safari browser rows",
        present=_safaridriver_enabled,
        command=lambda manager: provision.privileged([_SAFARIDRIVER, "--enable"]),
        manual=f"run `sudo {_SAFARIDRIVER} --enable`",
    ),
    provision.Prerequisite(
        name=f"the setting {_WEBGPU_ON_VMS} (not an install: a user default, global, that only a virtual machine needs)",
        purpose="WebGPU in Safari, which WebKit turns off in a virtual machine",
        present=_webgpu_allowed_on_vms,
        command=lambda manager: ["defaults", "write", "-g", _WEBGPU_ON_VMS, "-bool", "YES"],
        manual=f"run `defaults write -g {_WEBGPU_ON_VMS} -bool YES`",
    ),
]


# --- emdawnwebgpu (the web WebGPU provider) ---


# Dawn's WebGPU-on-the-browser implementation for Emscripten: webgpu.cpp plus four JS libraries, which the build precompiles and links into every wasm executable (tools/lib/emdawnwebgpu.py, src/WasmLink.props). Platform-independent source, so every platform takes the same zip. Coupled to the matched set (docs/wasm-toolchain.md): its release names the Emscripten it builds with, and its webgpu.h must agree with wgpu-native's on every shared item, which the build checks. Bumping: pick a release at least two weeks old from https://github.com/google/dawn/releases, update the tag and the digest GitHub lists for the zip, and rerun test-all.
_EMDAWNWEBGPU_TAG = "v20261119.211954"
_EMDAWNWEBGPU_SHA256 = "03e346b11e173fceba561b496b862dddbc1d114fb38985f9440eb4c7ea9a25e4"
_EMDAWNWEBGPU_ASSET = provision.Asset(url=f"https://github.com/google/dawn/releases/download/{_EMDAWNWEBGPU_TAG}/emdawnwebgpu_pkg-{_EMDAWNWEBGPU_TAG}.zip", probe=os.path.join("emdawnwebgpu_pkg", "webgpu", "src", "webgpu.cpp"))
EMDAWNWEBGPU = provision.Artifact(
    name="emdawnwebgpu",
    version=_EMDAWNWEBGPU_TAG,
    assets={key: _EMDAWNWEBGPU_ASSET for key in (("linux", Arch.X64), ("linux", Arch.ARM64), ("windows", Arch.X64), ("windows", Arch.ARM64), ("darwin", Arch.X64), ("darwin", Arch.ARM64))},
    unsupported="emdawnwebgpu is platform-independent source; this platform's key is missing from the table.",
    sha256=lambda url: _EMDAWNWEBGPU_SHA256,
)


def emdawnwebgpu_notices(package: str) -> notices.Component:
    """The notices of the emdawnwebgpu package (unpacked at `package`) a web build compiles in: every license file it carries."""
    return notices.files_component(f"emdawnwebgpu {_EMDAWNWEBGPU_TAG} (Dawn's WebGPU bindings, compiled into the web build)", package, notices.tree_license_files(package))


def _ensure_emdawnwebgpu(session: provision.Session) -> str:
    """The unpacked package's root (emdawnwebgpu_pkg), which holds webgpu/ and webgpu_cpp/."""
    return os.path.join(provision.resolve_artifact(session, EMDAWNWEBGPU), "emdawnwebgpu_pkg")


# --- Node (the wasm-desktop target's engine and the wasm test runner) ---


# The matched set (docs/wasm-toolchain.md) pins the Node major: V8's wasm-EH flavor support moves by major, so any v24 on PATH is used, an x64 one emulated on ARM64 Windows included, since what it runs is the same wasm and JavaScript. The exact version is only what gets installed when none is.
_NODE_MAJOR = 24
_NODE_VERSION = "24.22.3"


def _node_asset(platform_name: str, extension: str, executable: str) -> provision.Asset:
    stem = f"node-v{_NODE_VERSION}-{platform_name}"
    return provision.Asset(url=f"https://nodejs.org/dist/v{_NODE_VERSION}/{stem}.{extension}", probe=os.path.join(stem, executable))


def _node_sha256(url: str) -> str:
    listing_url = f"https://nodejs.org/dist/v{_NODE_VERSION}/SHASUMS256.txt"
    with provision.open_url(listing_url, timeout=60) as response:
        listing = response.read().decode("utf-8")
    name = os.path.basename(url)
    for line in listing.splitlines():
        parts = line.split()
        if len(parts) == 2 and parts[1] == name:
            return parts[0]
    raise provision.Abort(f"{listing_url} lists no checksum for {name}; refusing to install it unverified")


NODE = provision.Artifact(
    name="node",
    version=_NODE_VERSION,
    assets={
        ("linux", Arch.X64): _node_asset("linux-x64", "tar.xz", os.path.join("bin", "node")),
        ("linux", Arch.ARM64): _node_asset("linux-arm64", "tar.xz", os.path.join("bin", "node")),
        ("windows", Arch.X64): _node_asset("win-x64", "zip", "node.exe"),
        ("windows", Arch.ARM64): _node_asset("win-arm64", "zip", "node.exe"),
        ("darwin", Arch.X64): _node_asset("darwin-x64", "tar.gz", os.path.join("bin", "node")),
        ("darwin", Arch.ARM64): _node_asset("darwin-arm64", "tar.gz", os.path.join("bin", "node")),
    },
    unsupported=f"Install Node {_NODE_MAJOR} from https://nodejs.org/ and re-run.",
    sha256=_node_sha256,
)


def _node_version(node: str) -> str:
    try:
        result = subprocess.run([node, "--version"], capture_output=True, text=True, timeout=30)
    except (subprocess.TimeoutExpired, OSError):
        return ""
    return result.stdout.strip()


def _ensure_node(session: provision.Session) -> str:
    on_path = shutil.which("node")
    if on_path is not None and _node_version(on_path).startswith(f"v{_NODE_MAJOR}."):
        return on_path
    if on_path is not None:
        print(f"The node on PATH ({on_path}) is {_node_version(on_path) or 'of unknown version'}, not the matched set's v{_NODE_MAJOR}.x; using a provisioned Node {_NODE_VERSION} for this run.")
    node = os.path.join(provision.resolve_artifact(session, NODE), provision.artifact_asset(NODE).probe)
    _prepend_path(os.path.dirname(node))
    return node


# --- Chrome for Testing (the browser test cells' pinned browser) ---


# Always ours, never a system Chrome: Chrome's version decides the WebGPU implementation (Dawn) and its software rasterizer under the web golden tests. Bumping: pick a Stable version at least two weeks old from https://googlechromelabs.github.io/chrome-for-testing/ and rerun test-all.
_CHROME_VERSION = "157.0.8103.78"
CHROME_OVERRIDE = "BUCKMINSTER_CHROME"


def _chrome_asset(platform_name: str, executable: str) -> provision.Asset:
    return provision.Asset(url=f"https://storage.googleapis.com/chrome-for-testing-public/{_CHROME_VERSION}/{platform_name}/chrome-{platform_name}.zip", probe=os.path.join(f"chrome-{platform_name}", executable))


CHROME = provision.Artifact(
    name="chrome-for-testing",
    version=_CHROME_VERSION,
    assets={
        ("linux", Arch.X64): _chrome_asset("linux64", "chrome"),
        ("linux", Arch.ARM64): _chrome_asset("linux-arm64", "chrome"),
        ("windows", Arch.X64): _chrome_asset("win64", "chrome.exe"),
        ("darwin", Arch.X64): _chrome_asset("mac-x64", os.path.join("Google Chrome for Testing.app", "Contents", "MacOS", "Google Chrome for Testing")),
        ("darwin", Arch.ARM64): _chrome_asset("mac-arm64", os.path.join("Google Chrome for Testing.app", "Contents", "MacOS", "Google Chrome for Testing")),
    },
    # None for ARM64 Windows (WAITING.md "Chrome for Testing: no ARM64 Windows build"); no row runs Chrome on Windows.
    unsupported=f"Chrome for Testing has no build for this platform; point {CHROME_OVERRIDE} at a Chrome {_CHROME_VERSION.split('.')[0]} binary (unpinned, so web golden results may differ).",
)


def _ensure_chrome(session: provision.Session) -> str:
    override = os.environ.get(CHROME_OVERRIDE)
    if override is not None:
        print(f"Warning: {CHROME_OVERRIDE}={override} bypasses the pinned Chrome for Testing {_CHROME_VERSION}; browser test results (web goldens especially) may differ from the pinned browser's.")
        return override
    return os.path.join(provision.resolve_artifact(session, CHROME), provision.artifact_asset(CHROME).probe)


# Chrome for Testing's runtime libraries on pacman systems, which its download doesn't list (it ships deb.deps and rpm.deps): deb.deps, translated.
_CHROME_PACMAN = ("alsa-lib", "at-spi2-core", "ca-certificates", "cairo", "curl", "dbus", "expat", "glib2", "gtk3", "libcups", "libx11", "libxcb", "libxcomposite", "libxdamage", "libxext", "libxfixes", "libxkbcommon", "libxrandr", "mesa", "nspr", "nss", "pango", "systemd-libs", "ttf-liberation", "vulkan-icd-loader", "wget", "xdg-utils")


def _missing_libraries(binary: str, owner: str, bundled: str | None) -> list[str]:
    """The libraries `ldd binary` can't find. `bundled`, when set, is a directory of the binary's own libraries its launcher puts on the search path, which ldd must see too."""
    env = dict(os.environ)
    if bundled is not None:
        env["LD_LIBRARY_PATH"] = os.pathsep.join(path for path in (bundled, env.get("LD_LIBRARY_PATH", "")) if path)
    try:
        result = subprocess.run(["ldd", binary], capture_output=True, text=True, timeout=60, env=env)
    except (subprocess.TimeoutExpired, OSError) as error:
        raise provision.Abort(f"`ldd {binary}` failed ({error}); cannot tell whether {owner}'s libraries are installed")
    if result.returncode != 0:
        raise provision.Abort(f"`ldd {binary}` exited {result.returncode} ({result.stderr.strip()}); cannot tell whether {owner}'s libraries are installed")
    return [line.split()[0] for line in result.stdout.splitlines() if "not found" in line]


def chrome_deb_packages(deb_deps: str) -> tuple[str, ...]:
    """deb.deps lines are `name (>= version)` with `a | b` alternatives; apt takes the first alternative's bare name."""
    return tuple(line.split("|")[0].split("(")[0].strip() for line in deb_deps.splitlines() if line.strip())


def chrome_rpm_capabilities(rpm_deps: str) -> tuple[str, ...]:
    """rpm.deps lines are rpm capabilities, `(a or b)` for alternatives; dnf installs by capability, taking the first alternative."""
    capabilities: list[str] = []
    for line in rpm_deps.splitlines():
        line = line.strip()
        if not line:
            continue
        if line.startswith("("):
            line = line[1:].split(" or ")[0].strip()
        capabilities.append(line)
    return tuple(capabilities)


def _chrome_libraries(chrome: str) -> provision.Prerequisite:
    directory = os.path.dirname(chrome)
    packages: dict[str, tuple[str, ...]] = {"pacman": _CHROME_PACMAN}
    deb = os.path.join(directory, "deb.deps")
    if os.path.exists(deb):
        packages["apt-get"] = chrome_deb_packages(_read_text(deb))
    rpm = os.path.join(directory, "rpm.deps")
    if os.path.exists(rpm):
        packages["dnf"] = chrome_rpm_capabilities(_read_text(rpm))
    return provision.Prerequisite(
        name="Chrome's system libraries",
        purpose="the browser test cells' pinned Chrome",
        present=lambda: not _missing_libraries(chrome, "Chrome", None),
        packages=packages,
        manual=f"install the libraries `ldd {chrome}` reports as not found",
    )


# --- Firefox (the browser test cells' second browser) ---


# Always ours, never a system Firefox, for the same reason as Chrome: its version decides the WebGPU implementation (wgpu) the web cells test. Bumping: pick a release at least two weeks old from https://archive.mozilla.org/pub/firefox/releases/; find the candidate build that became it (the highest buildN under candidates/<version>-candidates/ whose win64 and win64-aarch64 installers' checksums match the release's SHA256SUMS); download that build's zip for each, check its firefox/application.ini BuildID against the release's (<platform>/en-US/firefox-<version>.json in the same candidate dir names it too), and pin its build number and both sha256s below; then rerun test-all on both platforms.
_FIREFOX_VERSION = "162.0"
_FIREFOX_CANDIDATE_BUILD = 1
FIREFOX_OVERRIDE = "BUCKMINSTER_FIREFOX"
_FIREFOX_RELEASES = f"https://archive.mozilla.org/pub/firefox/releases/{_FIREFOX_VERSION}"
# Windows releases ship only installers. The release candidate that became the release publishes the same build as a plain zip (its application.ini carries the release's BuildID), which the existing unpacking handles; Mozilla's SHA256SUMS and signed SHA512SUMS don't list it, so its checksum is pinned here, taken from a download checked against the release's BuildID. See WAITING.md "Firefox on Windows: installed from the candidates zip".
_FIREFOX_WINDOWS_ZIPS = {arch: f"https://archive.mozilla.org/pub/firefox/candidates/{_FIREFOX_VERSION}-candidates/build{_FIREFOX_CANDIDATE_BUILD}/{platform_name}/en-US/firefox-{_FIREFOX_VERSION}.zip" for arch, platform_name in ((Arch.X64, "win64"), (Arch.ARM64, "win64-aarch64"))}
_FIREFOX_WINDOWS_ZIPS_SHA256 = {
    _FIREFOX_WINDOWS_ZIPS[Arch.X64]: "ebaa790831754807d5564457d6fc032f002c59332aa2104e0c402eaca61105b9",
    _FIREFOX_WINDOWS_ZIPS[Arch.ARM64]: "3af945b88c70782ec92ef736c6643066d4fb5bf7a9bab65acd4cfb56daddb4f2",
}


def _firefox_sha256(url: str) -> str:
    if url in _FIREFOX_WINDOWS_ZIPS_SHA256:
        return _FIREFOX_WINDOWS_ZIPS_SHA256[url]
    listing_url = f"{_FIREFOX_RELEASES}/SHA256SUMS"
    with provision.open_url(listing_url, timeout=60) as response:
        listing = response.read().decode("utf-8")
    name = url.removeprefix(f"{_FIREFOX_RELEASES}/")
    for line in listing.splitlines():
        digest, _, listed = line.partition("  ")
        if listed == name:
            return digest
    raise provision.Abort(f"{listing_url} lists no checksum for {name}; refusing to install it unverified")


def _firefox_linux_asset(platform_name: str) -> provision.Asset:
    return provision.Asset(url=f"{_FIREFOX_RELEASES}/{platform_name}/en-US/firefox-{_FIREFOX_VERSION}.tar.xz", probe=os.path.join("firefox", "firefox"))


FIREFOX = provision.Artifact(
    name="firefox",
    version=_FIREFOX_VERSION,
    assets={
        ("linux", Arch.X64): _firefox_linux_asset("linux-x86_64"),
        ("linux", Arch.ARM64): _firefox_linux_asset("linux-aarch64"),
        **{("windows", arch): provision.Asset(url=url, probe=os.path.join("firefox", "firefox.exe")) for arch, url in _FIREFOX_WINDOWS_ZIPS.items()},
    },
    unsupported=f"Mozilla publishes Firefox for this platform only as an installer image; point {FIREFOX_OVERRIDE} at a Firefox {_FIREFOX_VERSION.split('.')[0]} binary (unpinned, so web results may differ).",
    sha256=_firefox_sha256,
)


def _ensure_firefox(session: provision.Session) -> str:
    override = os.environ.get(FIREFOX_OVERRIDE)
    if override:
        print(f"Warning: {FIREFOX_OVERRIDE}={override} bypasses the pinned Firefox {_FIREFOX_VERSION}; browser test results (web goldens especially) may differ from the pinned browser's.")
        return override
    return os.path.join(provision.resolve_artifact(session, FIREFOX), provision.artifact_asset(FIREFOX).probe)


# Firefox's runtime libraries beyond a base system, from the Depends of Mozilla's own firefox .deb, cut to those a desktop-less machine can lack, each under its current package name (Ubuntu 24.04's t64 names for apt). The libraries are libxul.so's, not the launcher's: the launcher links almost nothing.
_FIREFOX_PACKAGES = {
    "apt-get": ("libasound2t64", "libgtk-3-0", "libx11-xcb1", "libdbus-1-3"),
    "dnf": ("alsa-lib", "gtk3", "libX11-xcb", "dbus-libs"),
    "pacman": ("alsa-lib", "gtk3", "libx11", "dbus"),
}


def _firefox_libraries(firefox: str) -> provision.Prerequisite:
    directory = os.path.dirname(os.path.realpath(firefox))
    libxul = os.path.join(directory, "libxul.so")
    return provision.Prerequisite(
        name="Firefox's system libraries",
        purpose="the browser test cells' pinned Firefox",
        present=lambda: not _missing_libraries(libxul, "Firefox", directory),
        packages=_FIREFOX_PACKAGES,
        manual=f"install the libraries `LD_LIBRARY_PATH={directory} ldd {libxul}` reports as not found",
    )


# --- Android: the virtual device's prerequisite, and its Chromium ---


# No command: whether this account may use KVM is the machine's owner's to say, and nothing to install.
_KVM = provision.Prerequisite(
    name=f"{androidsdk.KVM}, readable and writable",
    purpose="the Android emulator, which is unusably slow without the processor's virtualization",
    present=androidsdk.kvm_usable,
    manual="turn on virtualization in the machine's firmware settings if /dev/kvm doesn't exist; otherwise add your account to the group that owns it (`sudo usermod -aG kvm $USER`, then log in again)",
)


# Chromium's own build for Android with a desktop's interface, from its continuous builds: the one x86-64 build with WebGPU, since phones' builds leave Dawn out on x86 (ui/gl/features.gni use_dawn), and pinned because those builds are neither tested nor kept in order. See WAITING.md "Android: WebGPU only in Chromium's desktop build". Bumping: take a revision from https://commondatastorage.googleapis.com/chromium-browser-snapshots/index.html?prefix=AndroidDesktop_x64/, update both constants, and rerun the Android rows 20 times.
_CHROMIUM_ANDROID_REVISION = "1782673"
_CHROMIUM_ANDROID_SHA256 = "a78ea9209688fd6931c90a4278fa616739ca199ce5832fa09707a89bd69a95b4"
_CHROMIUM_ANDROID_APK = "chrome-android-desktop/apks/ChromePublic.apk"
CHROMIUM_ANDROID = provision.Artifact(
    name=androidsdk.INSTALL_PREFIX + "chromium",
    version=_CHROMIUM_ANDROID_REVISION,
    assets={("linux", Arch.X64): provision.Asset(url=f"https://storage.googleapis.com/chromium-browser-snapshots/AndroidDesktop_x64/{_CHROMIUM_ANDROID_REVISION}/chrome-android-desktop.zip", probe=os.path.join(*_CHROMIUM_ANDROID_APK.split("/")), keep=(_CHROMIUM_ANDROID_APK,))},
    unsupported=androidsdk.LINUX_ONLY,
    sha256=lambda url: _CHROMIUM_ANDROID_SHA256,
)
