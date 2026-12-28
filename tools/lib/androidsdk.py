"""Google's Android SDK: its license, which only the user can accept, and the packages the tooling takes from it, as data.

Nothing here accepts the license for anyone, and nothing it covers is downloaded before the user has: `./tool.bat provision --android-sdk` shows Google's text and asks (accept), and records the answer for the user's account as the hash of the text shown. A build server names that hash in ACCEPT_ENV. An SDK already on the machine is neither used nor taken as acceptance.

Each package is a pinned download like any other (provision.Artifact), in a directory of its own; what runs against an SDK, such as the emulator, wants one tree, so ensure() links the packages a command needs into a root of their own. One acceptance covers every package, and a command fetches only the packages it names."""

import hashlib
import os
import tempfile
import xml.etree.ElementTree
from dataclasses import dataclass

from lib import provision
from lib.arch import Arch

# The terms the pinned packages below are under: the text of the `android-sdk-license` in _MANIFEST. Bumping a package means checking this against the manifest too (accept refuses a text that doesn't match), and a new hash makes everyone accept again.
LICENSE_SHA256 = "1f8729233617b193fd619213792ae16a41b95d2bbbf525dfe66998252ba68b16"
_LICENSE_ID = "android-sdk-license"
_REPOSITORY = "https://dl.google.com/android/repository"
_MANIFEST = f"{_REPOSITORY}/repository2-3.xml"
# Names the hash of the license whoever runs a build server has accepted, for a machine with no user to ask.
ACCEPT_ENV = "BUCKMINSTER_ANDROID_SDK_LICENSE"
_ACCEPTED_FILE = "android-sdk-license"
_ACCEPT_COMMAND = "./tool.bat provision --android-sdk"

LINUX_ONLY = "Android's SDK, its emulator included, is set up for Linux on x86-64 only"

# The processor's virtualization, without which the emulator is unusably slow.
KVM = "/dev/kvm"

# Every install made from here has it, so CI's caches can leave them all out by name (cicaches.paths_of).
INSTALL_PREFIX = "android-"


@dataclass(frozen=True)
class Package:
    # Where the SDK's own layout has it, '/'-separated.
    path: str
    artifact: provision.Artifact
    # The archive's one top directory, which goes at `path`.
    top: str


def _package(path: str, name: str, version: str, archive: str, sha256: str, top: str, probe: str) -> Package:
    # Linux on x86-64 only: it is the one host with a device to run them on.
    asset = provision.Asset(url=f"{_REPOSITORY}/{archive}", probe=os.path.join(top, probe))
    return Package(path, provision.Artifact(INSTALL_PREFIX + name, version, {("linux", Arch.X64): asset}, LINUX_ONLY, lambda url: sha256), top)


# The stable channel's packages in Google's manifests, which list a SHA-1 for each archive; the SHA-256 here is of a download checked against that. Bumping: take the version, archive name and checksum from _MANIFEST (the system image's from sys-img/google_apis/sys-img2-3.xml beside it), check LICENSE_SHA256, and rerun the Android rows.
PLATFORM_TOOLS = _package("platform-tools", "platform-tools", "37.0.3", "platform-tools_r37.0.3-linux.zip", "214548146cadb2ca3508143d8a1d4be4c59de5bb837253e3ede89ed74cf450d1", "platform-tools", "adb")
EMULATOR = _package("emulator", "emulator", "37.3.10", "emulator-linux_x64-16970787.zip", "a4405349d8a9c52136ab7861e5331dc40e85574bd91cb8889a298a2ff4c52e26", "emulator", "emulator")
SYSTEM_IMAGE = _package("system-images/android-36/google_apis/x86_64", "system-image-36-google-apis", "7", "sys-img/google_apis/x86_64-36_r07.zip", "b1bb0769d0bed7698e61f203d7dc9bf6e7c37cd01a39d0d8788a11186bc78160", "x86_64", "system.img")

PLATFORM = _package("platforms/android-37.0", "platform-37.0", "2", "platform-37.0_r02.zip", "840b23e827f96e64aea4c89a1194aac3dc5f6bad37edb231c5c795d890330e8d", "android-37.0", "android.jar")
BUILD_TOOLS = _package("build-tools/36.1.0", "build-tools", "36.1.0", "build-tools_r36.1_linux.zip", "a7b5889e4a79fcf3b0976bef40d401f4240fb1eed891d9d91169da1111e11d78", "android-16", "zipalign")
NDK = _package("ndk/28.2.13676358", "ndk", "28.2.13676358", "android-ndk-r28c-linux.zip", "dfb20d396df28ca02a8c708314b814a4d961dc9074f9a161932746f815aa552f", "android-ndk-r28c", "source.properties")

# What a virtual device needs (lib/androidemulator.py).
DEVICE_PACKAGES = (PLATFORM_TOOLS, EMULATOR, SYSTEM_IMAGE)
# What building an app does: the platform src/host-android-app names as its TargetFramework, the tools .NET's android workload packages it with, and the NDK that links its native code. The workload's version decides which of the first two it takes.
BUILD_PACKAGES = (PLATFORM_TOOLS, PLATFORM, BUILD_TOOLS, NDK)


def _accepted_file() -> str:
    return os.path.join(provision.user_cache_root(), _ACCEPTED_FILE)


def supported() -> bool:
    """Whether there are packages for this kind of machine."""
    return provision.platform_key() in EMULATOR.artifact.assets


def unusable() -> str | None:
    """Why this machine can't run a virtual device, or None: there are no packages for it, the license isn't accepted (not_accepted), or the account can't use KVM. Where ACCEPT_ENV names the license, missing KVM is no reason to leave the device out: a build server set up for the Android tests must fail without it, not quietly stop running them, so what needs the device goes on to its provisioning, which refuses (toolchains)."""
    if not supported():
        return LINUX_ONLY
    refused = not_accepted()
    if refused is None and not kvm_usable() and not os.environ.get(ACCEPT_ENV):
        return f"the Android emulator needs {KVM}, which this account can't open; `{_ACCEPT_COMMAND}` says what to do"
    return refused


def kvm_usable() -> bool:
    return os.access(KVM, os.R_OK | os.W_OK)


def not_accepted() -> str | None:
    """Why the packages can't be used yet, or None once the user, or whoever runs this build server, has accepted the license. Raises Abort when ACCEPT_ENV names another text: a server whose acceptance went stale must not quietly stop using the SDK."""
    named = os.environ.get(ACCEPT_ENV, "")
    if named == LICENSE_SHA256:
        return None
    if named:
        raise provision.Abort(f"{ACCEPT_ENV}={named!r} isn't the hash of the Android SDK license the pinned packages are under. Read the license (`{_ACCEPT_COMMAND}` shows it and its hash), and set the variable to its hash if you accept it, or unset it")
    try:
        with open(_accepted_file(), encoding="utf-8") as handle:
            recorded = handle.read().strip()
    except FileNotFoundError:
        return f"Google's Android SDK license hasn't been accepted; `{_ACCEPT_COMMAND}` shows it and asks"
    if recorded != LICENSE_SHA256:
        return f"Google's Android SDK license has changed since you accepted it; `{_ACCEPT_COMMAND}` shows the new one and asks"
    return None


def license_text(manifest: str) -> str:
    """The SDK license's text, from Google's package manifest."""
    texts = [element.text for element in xml.etree.ElementTree.fromstring(manifest).iter("license") if element.get("id") == _LICENSE_ID]
    if len(texts) != 1 or not texts[0]:
        raise provision.Abort(f"{_MANIFEST} should hold one {_LICENSE_ID!r}; found {len(texts)}")
    return texts[0]


def _fetch_manifest() -> str:
    with provision.open_url(_MANIFEST, timeout=60) as response:
        return response.read().decode("utf-8")


def accept(session: provision.Session) -> None:
    """Shows Google's license and records the user's acceptance of it, for their account. Raises Abort when there's no terminal to ask at, whatever provision.YES_ENV says, since that answers for installs and not for terms, and when the user declines."""
    text = license_text(_fetch_manifest())
    digest = hashlib.sha256(text.encode("utf-8")).hexdigest()
    if digest != LICENSE_SHA256:
        raise provision.Abort(f"Google's Android SDK license isn't the one the pinned packages were taken under any more (its hash is {digest}, not {LICENSE_SHA256}); someone has to read the new terms and update tools/lib/androidsdk.py before anyone can accept them")
    print(text)
    print("--------")
    print(f"That is Google's Android SDK license, from {_MANIFEST}. Buckminster's tooling downloads the SDK's packages only for those who accept it.")
    print(f"Its hash is {digest}. A build server run by someone who accepts it names that in {ACCEPT_ENV}.")
    if not_accepted() is None:
        print("You have already accepted it.")
        return
    if not session.interactive:
        raise provision.Abort(f"accepting a license needs a person at a terminal; run `{_ACCEPT_COMMAND}` in one")
    if session.ask("Do you accept it? Type 'accept' to, anything else to decline: ").strip().lower() != "accept":
        raise provision.Abort("the license wasn't accepted, so nothing was recorded or downloaded")
    os.makedirs(provision.user_cache_root(), exist_ok=True)
    with tempfile.NamedTemporaryFile("w", encoding="utf-8", dir=provision.user_cache_root(), delete=False) as handle:
        handle.write(digest + "\n")
    os.replace(handle.name, _accepted_file())
    print(f"Recorded in {_accepted_file()}; delete that file to withdraw it.")


def ensure(session: provision.Session, packages: tuple[Package, ...]) -> str:
    """An SDK root holding exactly `packages`, each installed if it's missing. Raises Abort while the license isn't accepted, before anything is looked for."""
    refused = not_accepted()
    if refused is not None:
        raise provision.Abort(refused)
    links = {package.path: os.path.join(provision.resolve_artifact(session, package.artifact), package.top) for package in packages}
    # Named by what it links to, so a bump, or an install moved to another scope, gets a root of its own and a run using the old one keeps it.
    digest = hashlib.sha256("\n".join(f"{path}={links[path]}" for path in sorted(links)).encode("utf-8")).hexdigest()[:16]
    relative = os.path.join(INSTALL_PREFIX + "sdk", digest)
    # Looked for first, since asking where installs go, or waiting for another's to finish, is for installing.
    for existing in (provision.local_root(session.repo), provision.user_cache_root()):
        if os.path.isdir(os.path.join(existing, relative)):
            return os.path.join(existing, relative)
    install_root = session.install_root()
    root = os.path.join(install_root, relative)
    with session.lock(install_root):
        if not os.path.isdir(root):
            os.makedirs(os.path.dirname(root), exist_ok=True)
            with tempfile.TemporaryDirectory(prefix=".staging-", dir=os.path.dirname(root)) as staging:
                tree = os.path.join(staging, "sdk")
                for path, target in links.items():
                    link = os.path.join(tree, *path.split("/"))
                    os.makedirs(os.path.dirname(link), exist_ok=True)
                    os.symlink(target, link, target_is_directory=True)
                os.rename(tree, root)
    return root
