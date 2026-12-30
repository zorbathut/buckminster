"""What test-all's export-android row asks of an exported package (androidexport) with the tools of Google's that read one, and the throwaway keys it signs with: an APK as it is, a bundle by the APK that Google's bundletool makes of it, as Google Play does."""

import glob
import os
import re
import struct
import subprocess
import tempfile
import zipfile

from lib import androidapp
from lib import androidexport
from lib import androidsigning
from lib import appinfo
from lib import projectgen

# No part of anything else the row names, so that finding it in a message means it was shown.
PASSWORD = "xyzzy-plugh"
_TARGET_API = projectgen.ANDROID_TARGET_FRAMEWORK.rsplit("android", 1)[1].split(".")[0]
# Android's names for the numbers in a compiled manifest.
_ORIENTATIONS = {"landscape": "6", "portrait": "7"}
# What phones with 16 KB pages load a library by, which Google Play requires.
_PAGE = 0x4000


def _run(command: list[str]) -> str:
    completed = subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace")
    if completed.returncode != 0:
        raise RuntimeError(f"`{' '.join(command)}` failed (exit {completed.returncode}): {completed.stdout}{completed.stderr}")
    return completed.stdout


def make_key(jdk: str, keystore: str, alias: str, owner: str, algorithm: str = "RSA") -> androidsigning.Request:
    """A new key of `owner`'s in `keystore`, whose password is PASSWORD."""
    _run([os.path.join(jdk, "bin", "keytool"), "-genkeypair", "-keystore", keystore, "-alias", alias, "-storepass", PASSWORD, "-keyalg", algorithm, "-validity", "2", "-dname", f"CN={owner}"])
    return androidsigning.Request(keystore, alias)


def refusal_problems(tools: androidapp.Tools, scratch: str, good: androidsigning.Request) -> list[str]:
    """Which keys that can't or mustn't sign an export open_key takes, or refuses for a reason that names another thing."""
    debug = make_key(tools.jdk, os.path.join(scratch, "debug.jks"), "androiddebugkey", "Android Debug")
    junk = os.path.join(scratch, "junk.jks")
    with open(junk, "w", encoding="utf-8") as handle:
        handle.write("not a keystore")
    strange = make_key(tools.jdk, os.path.join(scratch, "strange.jks"), "strange", "Buckminster Tests", algorithm="Ed25519")
    cases = {
        "a wrong password": (good, "wrong password", "password was incorrect"),
        "an unknown alias": (androidsigning.Request(good.keystore, "nobody"), PASSWORD, "<nobody> does not exist"),
        "a debug key": (debug, PASSWORD, "debug key"),
        "a kind of key Android doesn't take": (strange, PASSWORD, "EdDSA"),
        "a file that is no keystore": (androidsigning.Request(junk, good.alias), PASSWORD, "junk.jks"),
    }
    problems: list[str] = []
    for case, (request, password, expected) in cases.items():
        try:
            androidsigning.open_key(tools.jdk, tools.build_tools, request, password)
        except androidsigning.SigningError as error:
            if expected not in str(error) or password in str(error):
                problems.append(f"{case} is refused with {str(error)!r}, which should say {expected!r} and not the password")
            continue
        problems.append(f"{case} isn't refused")
    return problems


def apk_from_bundle(tools: androidapp.Tools, bundle: str, key: androidsigning.Key, apk: str) -> None:
    """The one APK for every device that bundletool, which .NET's android workload carries, makes of `bundle`."""
    found = glob.glob(os.path.join(os.path.dirname(os.path.realpath(tools.dotnet)), "packs", "Microsoft.Android.Sdk.Linux", "*", "tools", "bundletool.jar"))
    newest = max(found, key=lambda path: [int(part) for part in re.findall(r"\d+", path.split(os.sep)[-3])])
    with tempfile.TemporaryDirectory(dir=os.path.dirname(apk)) as scratch:
        password = os.path.join(scratch, "password")
        with open(password, "w", encoding="utf-8") as handle:
            handle.write(PASSWORD)
        apks = os.path.join(scratch, "all.apks")
        _run([os.path.join(tools.jdk, "bin", "java"), "-jar", newest, "build-apks", "--mode=universal", f"--bundle={bundle}", f"--output={apks}", f"--aapt2={os.path.join(tools.build_tools, 'aapt2')}", f"--ks={key.keystore}", f"--ks-key-alias={key.alias}", f"--ks-pass=file:{password}"])
        with zipfile.ZipFile(apks) as archive, open(apk, "wb") as handle:
            handle.write(archive.read("universal.apk"))


def bundle_certificate_problems(jdk: str, bundle: str, key: androidsigning.Key) -> list[str]:
    printed = _run([os.path.join(jdk, "bin", "keytool"), "-J-Duser.language=en", "-printcert", "-jarfile", bundle])
    found = [fingerprint.replace(":", "").lower() for fingerprint in re.findall(r"SHA256: ([0-9A-F:]{95})", printed)]
    return [] if found == [key.certificate] else [f"{bundle} is signed with {found}, not {key.certificate}"]


def apk_problems(tools: androidapp.Tools, apk: str, layout: projectgen.Layout, key: androidsigning.Key) -> list[str]:
    """What a phone would be told otherwise than project.xml's <app> has it, or that Google Play wouldn't take."""
    app = layout.app
    aapt = os.path.join(tools.build_tools, "aapt2")
    badging = _run([aapt, "dump", "badging", apk])
    manifest = _run([aapt, "dump", "xmltree", apk, "--file", "AndroidManifest.xml"])
    resources = _run([aapt, "dump", "resources", apk])
    backup = re.search(r"xml/backup_rules\n\s+\([^)]*\) \(file\) (\S+)", resources)
    copied = [] if backup is None else re.findall(r"E: ([\w-]+) |A: \w+=\"([^\"]*)\"", _run([aapt, "dump", "xmltree", apk, "--file", backup[1]]))
    signed = _run([os.path.join(tools.jdk, "bin", "java"), "-jar", os.path.join(tools.build_tools, "lib", "apksigner.jar"), "verify", "--print-certs", apk])
    problems = [f"the APK's {what} isn't {expected!r}" for what, expected, found in (
        ("id, build and version", f"package: name='{app.id}' versionCode='{app.build}' versionName='{app.version}' ", badging),
        ("name", f"application-label:'{layout.name}'\n", badging),
        ("permission for the internet", "uses-permission: name='android.permission.INTERNET'\n", badging),
        ("processor", f"native-code: '{androidexport.PROCESSOR.abi}'\n", badging),
        ("target, which Google Play has a least one for", f"targetSdkVersion:'{_TARGET_API}'\n", badging),
        ("category, a game", "android:appCategory(0x01010545)=0\n", manifest),
        ("certificate", f"certificate SHA-256 digest: {key.certificate}\n", signed),
    ) if expected not in found]
    problems += [f"the APK asks for the permission {name}" for name in re.findall(r"uses-permission: name='([^']+)'", badging) if name != "android.permission.INTERNET"]
    # Of each kind of copy Android makes, the saves and nothing else.
    if [element or value for element, value in copied] != ["data-extraction-rules", *(part for kind in ("cloud-backup", "device-transfer") for part in (kind, "include", "file", "saves"))] or "dataExtractionRules" not in manifest:
        problems.append(f"the APK has Android copy something else than its saves: {copied}")
    if "application-debuggable" in badging:
        problems.append("the APK is debuggable")
    orientation = re.search(r"screenOrientation\(0x0101001e\)=(\S+)", manifest)
    if (orientation[1] if orientation is not None else None) != (_ORIENTATIONS[app.orientation] if app.orientation is not None else None):
        problems.append(f"the APK's orientation is {orientation[1] if orientation is not None else 'none'}, not {app.orientation}")
    # Signed or not, an entry stored whole must stay aligned.
    _run([os.path.join(tools.build_tools, "zipalign"), "-c", "-P", "16", "4", apk])
    with zipfile.ZipFile(apk) as archive:
        problems += _icon_problems(archive, resources, layout.project_dir, app)
        for name in archive.namelist():
            if name.endswith(".so") and (alignment := _load_alignment(archive.read(name))) % _PAGE != 0:
                problems.append(f"{name} is aligned to {alignment} bytes, not {_PAGE}")
    return problems


def _icon_problems(archive: zipfile.ZipFile, resources: str, project_dir: str, app: appinfo.App) -> list[str]:
    assert app.icon is not None
    problems: list[str] = []
    for layer, source in (("icon_foreground", app.icon.foreground), ("icon_background", app.icon.background)):
        path = re.search(rf"drawable/{layer}\n\s+\([^)]*\) \(file\) (\S+)", resources)
        if path is None:
            problems.append(f"the APK has no {layer}")
            continue
        with open(os.path.join(project_dir, source), "rb") as handle:
            # The build packs an image tighter, so its size alone is compared, which the app fixture's two differ in.
            if archive.read(path[1])[:24] != handle.read(24):
                problems.append(f"the APK's {layer} isn't of {source}'s size")
    return problems


def _load_alignment(library: bytes) -> int:
    """The least alignment of a 64-bit library's loaded segments."""
    headers, = struct.unpack_from("<Q", library, 0x20)
    size, count = struct.unpack_from("<HH", library, 0x36)
    segments = [struct.unpack_from("<IIQQQQQQ", library, headers + size * index) for index in range(count)]
    return min(segment[7] for segment in segments if segment[0] == 1)
