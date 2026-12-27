"""The software Vulkan driver the GPU-less runs render on (toolchains.Need.SOFTWARE_VULKAN), Linux only: lavapipe, mesa's. It is had three ways (provision.Route): a system install (the distro's package), found first and never installed over; or the pinned build, conda-forge's mesa-lavapipe with every library it needs, installed into the checkout or user-wide by a pinned micromamba from the committed lock (LOCK_DIR), so no sudo is needed. BUCKMINSTER_SOFTWARE_VULKAN=pinned skips the system install, for CI, the remote test image and anyone reproducing them, so the rasterizer under the goldens there is the pinned one.

Resolution exports the chosen ICD manifest as ICD_ENV (toolchains.ensure_toolchains), and each consumer points only its own children at it: the smokes and Firefox's WebGPU at it alone (vulkan_env_only), the native test suites of test, test-all and coverage at it beside the machine's own drivers, so a GPU is still used where there is one (native_suite_env).

The pinned build's libraries are renamed at install (isolate), since a process that already loaded the system's copy of one would otherwise share it. Accepted limitation: renaming separates the libraries but not their symbol versions, so a process that has already loaded a system LLVM of the same major version as the pinned one (mesa's, as Firefox does for GL on a distro that ships that LLVM) binds some of lavapipe's LLVM calls to it, and lavapipe fails there: Firefox's WebGPU on Arch with LLVM 23 and BUCKMINSTER_SOFTWARE_VULKAN=pinned. Ubuntu's mesa (LLVM 19, 20) isn't affected, and a machine with a system lavapipe uses that one."""

import ctypes
import ctypes.util
import functools
import glob
import hashlib
import json
import os
import platform
import subprocess
import sys
import tempfile

from collections.abc import Callable, Mapping

from lib import elf
from lib import provision

# The resolved ICD manifest, exported for the run (toolchains.ensure_toolchains) and read by vulkan_env_only and vulkan_env_added.
ICD_ENV = "BUCKMINSTER_SOFTWARE_VULKAN_ICD"
# Set to "pinned" to never use a system lavapipe.
PINNED_ENV = "BUCKMINSTER_SOFTWARE_VULKAN"

# Not 26.3 or later as conda-forge builds them, on which Firefox's WebGPU fails whenever about half the machine's memory is in use, so a green test-all doesn't clear a bump: first do the check in WAITING.md "lavapipe 26.3: Firefox's WebGPU fails once half the machine's memory is in use".
#
# Bumping: change MESA, run `./tool.bat provision --relock-lavapipe`, and rerun test-all here, on ilmarinen and on CI (every platform's goldens, since the native ones are made on this rasterizer). Recheck mesa_temp_dir's path against the new version too (WAITING.md "lavapipe: processes starting together segfault").
MESA = "26.2.6"
MESA_SPEC = f"mesa-lavapipe=={MESA}"
# What the lock holds: lavapipe with everything it needs, and patchelf, which the install's finish renames its libraries with (isolate).
_SPECS = (MESA_SPEC, "patchelf")
LOCK_DIR = os.path.join("tools", "lib", "locks")
# conda's name for each platform, which names its lock file.
SUBDIRS = {("linux", "x86_64"): "linux-64", ("linux", "aarch64"): "linux-aarch64"}

# What finish_install makes of the linked packages, in the install's version: bump it with any change to that, so existing installs are redone.
_FINISH = 1
# The manifest the install's finish writes, which is also its probe: written last, so an install that has it is whole.
_MANIFEST = "buckminster_lvp_icd.json"
_DRIVER = os.path.join("lib", "libvulkan_lvp.so")
# Appended to the name of every library the pinned lavapipe loads (isolate), so none is ever the system's.
PRIVATE_SUFFIX = ".buckminster"
# Libraries the pinned lavapipe shares with the process rather than isolating, since the process hands it their objects or there must be one per process: the X connection a window system integration receives (winit's xcb connection, which lavapipe's own copy of libxcb would drive out of step with the process's, hanging the X server), and the C++ runtime and unwinder (two libstdc++ in one process break each other's locale state, which the validation layer then trips over). Each still comes with the install, for a process that hasn't loaded one; a process that has loads lavapipe only if its copy is new enough (libstdc++ from GCC 12 on, libxcb 1.15 on). Accepted limitation: the pinned lavapipe can't present to Wayland, and the tests present only to X11. conda-forge's 26.2 is built without Wayland; its 26.3 needs a newer client library than Ubuntu 24.04's that Firefox loads first, so that one would stay private and still couldn't present to a surface the process made with its own.
_SHARED = frozenset({"libxcb.so.1", "libX11-xcb.so.1", "libXau.so.6", "libXdmcp.so.6", "libgcc_s.so.1", "libstdc++.so.6"})
# What lavapipe may need from outside its install: glibc's own libraries, which every Linux has. Anything else must come with it.
_GLIBC = frozenset({"libc.so.6", "libm.so.6", "libdl.so.2", "libpthread.so.0", "librt.so.1", "ld-linux-x86-64.so.2", "ld-linux-aarch64.so.1"})

# The installer, from conda-forge itself: one static executable, in a tar.bz2 the existing unpacking handles. Not 2.10.0, which crashes in one offline install in about fifteen (WAITING.md "micromamba 2.10: intermittent crash installing offline").
_MICROMAMBA_VERSION = "2.9.0"
_MICROMAMBA_SHA256 = {
    f"https://conda.anaconda.org/conda-forge/linux-64/micromamba-{_MICROMAMBA_VERSION}-0.tar.bz2": "8761c382127e6363bd9e0a2451aa3ef90d071a79133f736e2f759a3bf13040dd",
    f"https://conda.anaconda.org/conda-forge/linux-aarch64/micromamba-{_MICROMAMBA_VERSION}-0.tar.bz2": "e705ffeed90ce0659eb546e4b1e1028c9eaf0bc9cc854867b19ac5ce0ba5852f",
}
MICROMAMBA_EXECUTABLE = os.path.join("bin", "micromamba")
MICROMAMBA = provision.Artifact(
    name="micromamba",
    version=_MICROMAMBA_VERSION,
    assets={key: provision.Asset(url=f"https://conda.anaconda.org/conda-forge/{subdir}/micromamba-{_MICROMAMBA_VERSION}-0.tar.bz2", probe=MICROMAMBA_EXECUTABLE) for key, subdir in SUBDIRS.items()},
    unsupported="the pinned lavapipe is installed only on x86_64 and aarch64 Linux.",
    sha256=_MICROMAMBA_SHA256.__getitem__,
)

# Where the loader looks for driver manifests itself: the system's dirs and the user's (XDG data dirs), so a lavapipe installed either way counts as there.
_SYSTEM_ICD_DIRS = ["/usr/share/vulkan/icd.d", "/usr/local/share/vulkan/icd.d", "/etc/vulkan/icd.d"]

# The Vulkan loader itself (libvulkan.so.1), which wgpu loads by name: a system library on every desktop, which lavapipe's package used to bring along. Still a system-only prerequisite, with no local route yet.
VULKAN_LOADER = provision.Prerequisite(name="the Vulkan loader", purpose="loading any Vulkan driver, lavapipe included", present=lambda: ctypes.util.find_library("vulkan") is not None, packages={"pacman": ("vulkan-icd-loader",), "apt-get": ("libvulkan1",), "dnf": ("vulkan-loader",)})

# The distro's lavapipe: the system route's install, through the package manager.
LAVAPIPE_SYSTEM = provision.Prerequisite(name="lavapipe (mesa's software Vulkan driver)", purpose="GPU-less native rendering (the smokes, Firefox's WebGPU and the native GPU tests)", present=lambda: system_icd() is not None, packages={"pacman": ("vulkan-swrast",), "apt-get": ("mesa-vulkan-drivers",), "dnf": ("mesa-vulkan-drivers",)})


def lock_path(repo: str, subdir: str) -> str:
    return os.path.join(repo, LOCK_DIR, f"lavapipe-{subdir}.txt")


def _icd_dirs() -> list[str]:
    home = os.path.join(os.environ.get("XDG_DATA_HOME", os.path.join(os.path.expanduser("~"), ".local", "share")), "vulkan", "icd.d")
    data = [os.path.join(directory, "vulkan", "icd.d") for directory in os.environ.get("XDG_DATA_DIRS", "").split(os.pathsep) if directory]
    return [home, *data, *_SYSTEM_ICD_DIRS]


def find_lavapipe_icd(directories: list[str]) -> str | None:
    """A lavapipe ICD manifest from `directories`, in their order: the one named for this machine's architecture (Debian's `lvp_icd.x86_64.json`), else an unsuffixed one (Arch's `lvp_icd.json`). Another architecture's manifest alone is None, never a guess."""
    for directory in directories:
        for name in (f"lvp_icd.{platform.machine()}.json", "lvp_icd.json"):
            path = os.path.join(directory, name)
            if os.path.isfile(path):
                return path
    return None


def system_icd() -> str | None:
    """A lavapipe installed on the system or for the user, as its ICD manifest; None without one."""
    return find_lavapipe_icd(_icd_dirs())


@functools.cache
def lavapipe_artifact(repo: str) -> provision.Artifact:
    """The pinned lavapipe: versioned by mesa's version, a digest of every lock and the finish's revision, so a change to any locked package, or to what the finish makes of them, installs afresh."""
    digest = hashlib.sha256()
    for subdir in sorted(SUBDIRS.values()):
        with open(lock_path(repo, subdir), "rb") as handle:
            digest.update(handle.read())
    assets: dict[tuple[str, str], provision.Asset | provision.SourceBuild | provision.Installer | provision.CondaLock] = {key: provision.CondaLock(lock=lock_path(repo, subdir), installer=MICROMAMBA, installer_executable=MICROMAMBA_EXECUTABLE, finish=finish_install, probe=_MANIFEST) for key, subdir in SUBDIRS.items()}
    return provision.Artifact(name="lavapipe", version=f"{MESA}-{digest.hexdigest()[:12]}-{_FINISH}", assets=assets, unsupported="install lavapipe with your package manager (mesa's Vulkan drivers).")


def routes(repo: str, manager: str | None) -> list[provision.Route]:
    """Software Vulkan's routes, each giving its ICD manifest: the system's lavapipe first, unless PINNED_ENV says pinned, then the pinned one, local or user-wide."""
    pinned = os.environ.get(PINNED_ENV, "")
    if pinned not in ("", "pinned"):
        raise provision.Abort(f"{PINNED_ENV}={pinned!r} isn't understood; set it to pinned (never use a system lavapipe) or leave it unset")
    artifact = lavapipe_artifact(repo)
    found: list[provision.Route] = []
    if pinned == "":
        # Installing only where this machine's package manager has the package: elsewhere a system preference falls to the pinned route, the nearest that can install.
        installable = provision.install_command(LAVAPIPE_SYSTEM, manager) is not None
        found.append(provision.Route(provision.Scope.SYSTEM, system_icd, functools.partial(_install_system, manager=manager) if installable else None))
    for route in provision.artifact_routes(repo, artifact):
        found.append(provision.Route(route.scope, functools.partial(_found_manifest, route.find), None if route.install is None else functools.partial(_installed_manifest, route.install)))
    return found


def _found_manifest(find: Callable[[], str | None]) -> str | None:
    install = find()
    return None if install is None else os.path.join(install, _MANIFEST)


def _installed_manifest(install: Callable[[provision.Session], str], session: provision.Session) -> str:
    return os.path.join(install(session), _MANIFEST)


def _install_system(session: provision.Session, manager: str | None) -> str:
    provision.require(session, [LAVAPIPE_SYSTEM], manager)
    icd = system_icd()
    if icd is None:
        raise provision.Abort("the system's lavapipe package installed, but no lavapipe ICD manifest appeared where the Vulkan loader looks")
    return icd


def mesa_temp_dir() -> str:
    """Where a mesa built without memfd_create, as the pinned lavapipe is, keeps the file behind device memory when XDG_RUNTIME_DIR isn't set: a path fixed in its source (os_create_anonymous_file), whatever TMPDIR says."""
    assert sys.platform != "win32"
    return f"/tmp/xdg-runtime-mesa-{os.getuid()}"


def ensure_mesa_temp_dir(env: Mapping[str, str], directory: str) -> None:
    """Makes `directory` (mesa_temp_dir), as mesa would, unless `env` names a runtime dir for it to use instead. Of several processes that find it missing at once, mesa fails all but the first, and lavapipe then segfaults while its devices are listed (WAITING.md "lavapipe: processes starting together segfault"). Only that race is handled: lavapipe segfaults the same way when the directory it uses is there but unusable, such as an XDG_RUNTIME_DIR that doesn't exist, after mesa's own error on stderr."""
    if not env.get("XDG_RUNTIME_DIR"):
        os.makedirs(directory, mode=0o700, exist_ok=True)


def _resolved_icd() -> str:
    icd = os.environ.get(ICD_ENV)
    if not icd:
        raise RuntimeError(f"no software Vulkan driver was resolved for this run ({ICD_ENV} is unset); toolchains.Need.SOFTWARE_VULKAN provisions it, so run through ./tool.bat")
    return icd


def vulkan_env_only(env: dict[str, str]) -> dict[str, str]:
    """`env` pointing the Vulkan loader at the run's software driver alone (ICD_ENV): VK_DRIVER_FILES, and VK_ICD_FILENAMES for loaders older than 1.3.234. For what must render on lavapipe whatever the machine has (the smokes, Firefox). Raises RuntimeError when provisioning resolved none."""
    icd = _resolved_icd()
    env = dict(env)
    env["VK_DRIVER_FILES"] = icd
    env["VK_ICD_FILENAMES"] = icd
    return env


def vulkan_env_added(env: dict[str, str]) -> dict[str, str]:
    """`env` offering the run's software driver beside the machine's own (VK_ADD_DRIVER_FILES, loader 1.3.234 or later), so a GPU is still the adapter where there is one and lavapipe is where there isn't: for the native test suites. A system lavapipe the loader finds by itself isn't added twice. Raises RuntimeError when provisioning resolved none."""
    icd = _resolved_icd()
    env = dict(env)
    if icd != system_icd():
        env["VK_ADD_DRIVER_FILES"] = os.pathsep.join(path for path in (icd, env.get("VK_ADD_DRIVER_FILES", "")) if path)
    return env


def native_suite_env(env: dict[str, str]) -> dict[str, str]:
    """The native test suites' `env` (test, test-all, coverage): on Linux with the run's software driver offered beside the machine's own (vulkan_env_added), elsewhere as it is, where no software driver is provisioned."""
    return vulkan_env_added(env) if sys.platform.startswith("linux") else dict(env)


def closure(directory: str, root: str, needed_of: Callable[[str], list[str]]) -> tuple[list[str], list[str]]:
    """The libraries in `directory` that `root` (a name there) needs, transitively and itself excluded, and every one it needs that's neither there nor glibc's, as `<needer> needs <name>`; both sorted. `needed_of` reads a library's dependencies from its path (elf.needed)."""
    members: set[str] = set()
    missing: list[str] = []
    pending = [root]
    seen: set[str] = set()
    while pending:
        name = pending.pop()
        if name in seen:
            continue
        seen.add(name)
        for dependency in needed_of(os.path.join(directory, name)):
            if dependency in _GLIBC:
                continue
            if os.path.exists(os.path.join(directory, dependency)):
                members.add(dependency)
                pending.append(dependency)
            else:
                missing.append(f"{name} needs {dependency}")
    members.discard(root)
    return sorted(members), sorted(missing)


def isolate(directory: str, root: str, members: list[str], needed_of: Callable[[str], list[str]], run: Callable[[list[str]], None], patchelf: str) -> None:
    """Gives every library of `members` (names in `directory`) a name of its own, PRIVATE_SUFFIX appended, as its file name and its soname, and points `root` and each member at the renamed ones (patchelf). A process that already loaded the system's copy of one of them (Firefox loads xcb's DRI3 extension and mesa's LLVM before Vulkan) would otherwise have lavapipe share that copy, whatever its version, since the dynamic linker loads a soname once; renamed, lavapipe's libraries load beside the system's. A member left out of `members` (_SHARED) keeps its name, so references to it reach the process's copy."""
    private = {name: name + PRIVATE_SUFFIX for name in members}
    for name, renamed in private.items():
        os.replace(os.path.realpath(os.path.join(directory, name)), os.path.join(directory, renamed))
        if os.path.lexists(os.path.join(directory, name)):
            os.remove(os.path.join(directory, name))
    for target in [root, *private.values()]:
        path = os.path.join(directory, target)
        command = [patchelf]
        if target != root:
            command += ["--set-soname", target]
        for dependency in needed_of(path):
            if dependency in private:
                command += ["--replace-needed", dependency, private[dependency]]
        if len(command) > 1:
            run([*command, path])


def _run_checked(command: list[str]) -> None:
    completed = subprocess.run(command, capture_output=True, text=True)
    if completed.returncode != 0:
        raise provision.Abort(f"`{' '.join(command)}` failed: {completed.stdout}{completed.stderr}")


def finish_install(install: str) -> None:
    """The pinned install's finish (provision.CondaLock): refuses one whose libraries need what it lacks, isolates them (isolate), then writes its manifest, the probe, from the one the package ships with the library path made relative to it."""
    lib = os.path.join(install, "lib")
    driver = os.path.basename(_DRIVER)
    members, missing = closure(lib, driver, elf.needed)
    if missing:
        raise provision.Abort(f"the pinned lavapipe in {install} needs libraries its lock doesn't bring ({'; '.join(missing)}); the lock in {LOCK_DIR} is out of date")
    isolate(lib, driver, [member for member in members if member not in _SHARED], elf.needed, _run_checked, os.path.join(install, "bin", "patchelf"))
    shipped = glob.glob(os.path.join(install, "share", "vulkan", "icd.d", "lvp_icd*.json"))
    if len(shipped) != 1:
        raise provision.Abort(f"the pinned lavapipe in {install} ships {len(shipped)} ICD manifests where one was expected: {shipped}")
    with open(shipped[0], encoding="utf-8") as handle:
        manifest = json.load(handle)
    manifest["ICD"]["library_path"] = _DRIVER
    with tempfile.NamedTemporaryFile("w", encoding="utf-8", dir=install, delete=False) as handle:
        json.dump(manifest, handle, indent=4)
    os.replace(handle.name, os.path.join(install, _MANIFEST))


def relock(repo: str, micromamba: str) -> None:
    """Solves MESA_SPEC for every platform with `micromamba` and writes each lock (LOCK_DIR)."""
    for subdir in sorted(SUBDIRS.values()):
        with tempfile.TemporaryDirectory() as scratch:
            env = dict(os.environ)
            env["HOME"] = scratch
            command = [micromamba, "create", "--dry-run", "--json", "--no-rc", "--no-env", "--root-prefix", os.path.join(scratch, "root"), "--prefix", os.path.join(scratch, "env"), "--platform", subdir, "--override-channels", "--channel", "conda-forge", *_SPECS]
            completed = subprocess.run(command, env=env, capture_output=True, text=True)
            if completed.returncode != 0:
                raise provision.Abort(f"solving {MESA_SPEC} for {subdir} failed:\n{completed.stdout}{completed.stderr}")
        links = sorted(json.loads(completed.stdout)["actions"]["LINK"], key=lambda link: link["name"])
        lines = [f"# {' '.join(_SPECS)} for {subdir}, solved by `./tool.bat provision --relock-lavapipe` (tools/lib/softvulkan.py); regenerate, never edit.", "@EXPLICIT", *(f"{link['url']}#sha256:{link['sha256']}" for link in links)]
        path = lock_path(repo, subdir)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8", newline="\n") as handle:
            handle.write("\n".join(lines) + "\n")
        print(f"Wrote {path} ({len(links)} packages).")
