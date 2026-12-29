"""An Android app of a project (projectgen's generated Android project), which .NET's android workload builds and packages (an APK): the project and the engine's assemblies, the .NET runtime, the engine's native libraries, the project's content as one archive (src/host-android/cs/ContentUnpacked.cs unpacks it), and the license notices. A development app is signed with the debug key the workload makes, with a placeholder id (projectgen.app_id), for one kind of processor. An export's is a release (androidexport). Then the app as it runs on a device, whose output Android's log carries (src/host-android/rust/streams.rs)."""

import dataclasses
import hashlib
import os
import re
import shlex
import shutil
import subprocess
import time
import zipfile
from typing import Protocol, TextIO

from lib import androidprocessor
from lib import androidsdk
from lib import cargodirs
from lib import notices
from lib import projectgen
from lib import shadergen

# What the app's Content.Directory is unpacked from (src/host-android/cs/HostAndroid.cs).
CONTENT_ARCHIVE = "content.zip"
CONTENT_DIGEST = "content.digest"
# zipfile's earliest time, so an archive depends on its content alone.
_ZIP_TIME = (1980, 1, 1, 0, 0, 0)


# --- Building one ---


@dataclasses.dataclass(frozen=True)
class Tools:
    """What builds an app beyond the engine's own toolchains."""
    dotnet: str
    sdk: str
    jdk: str

    @property
    def build_tools(self) -> str:
        """Google's tools that read, align and sign packages."""
        return os.path.join(self.sdk, *androidsdk.BUILD_TOOLS.path.split("/"))


def app_path(layout: projectgen.Layout, processor: androidprocessor.Processor) -> str:
    """The APK a build makes: the workload names it by the app's id, and the one it signed."""
    return os.path.join(_output_dir(layout, processor), f"{projectgen.app_id(layout.executable)}-Signed.apk")


def _output_dir(layout: projectgen.Layout, processor: androidprocessor.Processor) -> str:
    return os.path.join(os.path.dirname(layout.android_project), "out", processor.arch)


def _package_dir(layout: projectgen.Layout) -> str:
    """What the app's package carries as assets."""
    return os.path.join(os.path.dirname(layout.android_project), "package")


def write_content(content: str | None, package: str) -> None:
    """Puts the project's `content` directory, if it has one, into the `package` dir as an archive, with the digest that names it. An app tells new content by that, so the archive's bytes depend on the files' names and bytes alone."""
    archive_path = os.path.join(package, CONTENT_ARCHIVE)
    digest_path = os.path.join(package, CONTENT_DIGEST)
    if content is None:
        for path in (archive_path, digest_path):
            if os.path.exists(path):
                os.remove(path)
        return
    partial = archive_path + ".partial"
    files = sorted(os.path.relpath(os.path.join(directory, name), content).replace(os.sep, "/") for directory, _, names in os.walk(content) for name in names)
    with zipfile.ZipFile(partial, "w") as archive:
        for name in files:
            entry = zipfile.ZipInfo(name, _ZIP_TIME)
            entry.compress_type = zipfile.ZIP_DEFLATED
            with open(os.path.join(content, *name.split("/")), "rb") as handle:
                archive.writestr(entry, handle.read())
    with open(partial, "rb") as handle:
        digest = hashlib.sha256(handle.read()).hexdigest()
    os.replace(partial, archive_path)
    with open(digest_path, "w", encoding="utf-8") as handle:
        handle.write(digest)


def build(project_dir: str, engine_root: str, tools: Tools, processor: androidprocessor.Processor, shader_tools: shadergen.ShaderTools) -> projectgen.Layout:
    """Generates a project's glue, compiles its shaders and builds its app for `processor` (app_path), which the engine's native half for it (buildtargets.android_targets) must precede. Raises as projectgen.build does."""
    layout = projectgen.prepare(project_dir, engine_root, shader_tools)
    assets = _package_dir(layout)
    os.makedirs(assets, exist_ok=True)
    package(layout, engine_root, tools, processor, cargodirs.android_dir(engine_root, processor.triple), assets, _output_dir(layout, processor), ["-p:Configuration=Debug"], f"{layout.executable} (Android build)")
    return layout


def package(layout: projectgen.Layout, engine_root: str, tools: Tools, processor: androidprocessor.Processor, native_dir: str, assets: str, output_dir: str, properties: list[str], title: str) -> None:
    """Builds an app of the generated project into `output_dir`: the native libraries in `native_dir`, and as its assets what the dir `assets` holds once the content and the license notices, headed `title`, are in it. `properties` say what kind of build it is."""
    write_content(layout.content, assets)
    properties = [
        *properties,
        f"-p:AndroidSdkDirectory={tools.sdk}",
        f"-p:JavaSdkDirectory={tools.jdk}",
        f"-p:AndroidSdkBuildToolsVersion={os.path.basename(androidsdk.BUILD_TOOLS.path)}",
        f"-p:BuckminsterAndroidNativeDir={native_dir}/",
        f"-p:BuckminsterAndroidAssetsDir={assets}/",
        f"-p:BuckminsterAndroidAbi={processor.abi}",
        f"-p:BuckminsterAndroidRuntime={processor.runtime_identifier}",
    ]
    # The notices go into the package, so they come before it: what they need, the .NET packs the build uses, is known once those are resolved.
    _dotnet(layout.project_dir, engine_root, [tools.dotnet, "build", layout.android_project, "-t:ResolveFrameworkReferences", *properties])
    extensions = projectgen.msbuild_properties(layout.android_project, engine_root, tools.dotnet, properties, ["MSBuildProjectExtensionsPath"])["MSBuildProjectExtensionsPath"]
    try:
        notices.write_output(assets, extensions, title, engine=notices.native_notices_path(native_dir), game=layout.notices)
    except notices.NoticesError as error:
        raise projectgen.ProjectError(str(error)) from error
    # Whole each time, so nothing an earlier build put there stays.
    if os.path.lexists(output_dir):
        shutil.rmtree(output_dir)
    _dotnet(layout.project_dir, engine_root, [tools.dotnet, "build", layout.android_project, "--no-restore", *properties, "-o", output_dir])


def _dotnet(project_dir: str, engine_root: str, command: list[str]) -> None:
    print("Executing: " + " ".join(command))
    # cwd in the engine, as projectgen's own builds.
    code = subprocess.run(command, cwd=engine_root).returncode
    if code != 0:
        raise projectgen.ProjectBuildError(f"building {project_dir} for Android failed (dotnet exit {code}; its errors are above)")


def notices_problems(layout: projectgen.Layout, processor: androidprocessor.Processor, unpacked: str) -> list[str]:
    """What is wrong with the notices the built app carries, which are unpacked into the empty dir `unpacked`."""
    prefix = f"assets/{notices.NOTICES_DIR}/"
    with zipfile.ZipFile(app_path(layout, processor)) as package:
        package.extractall(unpacked, [name for name in package.namelist() if name.startswith(prefix)])
    return notices.output_problems(os.path.join(unpacked, "assets"), notices.ANDROID_EXPECTED, layout.notices)


# --- Running one ---


ACTIVITY = "buckminster.GameActivity"
# The launch request's extra with the game's arguments (src/host-android-app/cs/GameActivity.cs).
ARGUMENTS_EXTRA = "buckminster.args"
# The log's tags for what the app prints (src/host-android/rust/streams.rs).
STDOUT_TAG = "buckminster-out"
STDERR_TAG = "buckminster-err"
# The host's own, for what it can't print there.
HOST_TAG = "buckminster"
# One line of `logcat -v epoch`: when, which process and thread, the priority, the tag and the message.
LOG_LINE = re.compile(r"^\s*(?P<time>\d+\.\d+)\s+(?P<pid>\d+)\s+\d+ [A-Z] (?P<tag>.*?)\s*: (?P<message>.*)$")
# A message of the app's: its number among its tag's, then `|`, or `+` when the line goes on in the next (src/host-android/rust/logline.rs).
_MESSAGE = re.compile(r"^(?P<number>\d+)(?P<mark>[|+])(?P<text>.*)$")
# What the emulator's own graphics library prints to the app's standard error as Android's UI first draws.
_EMULATOR_NOISE = re.compile(r"^s_glBindAttribLocation: bind attrib \d+ name \w+$")
# How long one may take to write what became of a process that ended.
_REPORT_WAIT = 20.0


class Device(Protocol):
    """What running an app takes of a device, the emulator's (lib/androidemulator.py) or a phone (lib/androidphone.py)."""

    def shell(self, command: str, timeout: float = ...) -> str: ...

    def log_position(self) -> str: ...


class LaunchError(RuntimeError):
    """The app can't be launched so, or was and no process of it came; the message says why, or what Android said."""


class Stream:
    """One of the app's output streams, put together from its numbered messages as they are read from Android's log, which may give one more than once, and may have dropped some."""

    def __init__(self) -> None:
        self._next = 1
        self._partial = ""
        self._lines: list[str] = []
        self.missing: list[str] = []

    def add(self, message: str) -> None:
        """Takes the next message in the log's order. Raises ValueError for one the app didn't write."""
        parsed = _MESSAGE.match(message)
        if parsed is None:
            raise ValueError(f"not a numbered message: {message!r}")
        number = int(parsed["number"])
        if number < self._next:
            return
        if number > self._next:
            self.missing.append(f"{self._next}" if number == self._next + 1 else f"{self._next} to {number - 1}")
            if self._partial:
                # The rest is lost. Kept as a line, so what text() gave of it stays.
                self._lines.append(self._partial)
                self._partial = ""
        self._next = number + 1
        self._partial += parsed["text"]
        if parsed["mark"] == "|":
            self._lines.append(self._partial)
            self._partial = ""

    def text(self) -> str:
        """Whole lines, but for one the log hasn't the rest of."""
        return "".join(line + "\n" for line in self._lines) + self._partial


class RunningApp:
    """An app launched on a device, by its process: a launch after that one ended is another. What it prints is read from Android's log whenever it is asked for."""

    def __init__(self, device: Device, package: str, pid: int, launched: str) -> None:
        self._device = device
        self.package = package
        self.pid = pid
        self._launched = launched
        self._read_to = launched
        self._stdout = Stream()
        self._stderr = Stream()
        # By when each was logged, since the log may give one more than once.
        self._host: dict[str, str] = {}

    def running(self) -> bool:
        return str(self.pid) in _pids(self._device, self.package)

    def _read(self) -> None:
        for line in self._device.shell(f"logcat -d -v epoch -T {self._read_to} --pid={self.pid} -s {STDOUT_TAG} {STDERR_TAG} {HOST_TAG}", timeout=60).splitlines():
            parsed = LOG_LINE.match(line)
            if parsed is None:
                # Logcat's own headings.
                continue
            if parsed["tag"] == HOST_TAG:
                self._host[parsed["time"]] = parsed["message"]
            else:
                {STDOUT_TAG: self._stdout, STDERR_TAG: self._stderr}[parsed["tag"]].add(parsed["message"])
            self._read_to = parsed["time"]

    def stdout(self) -> str:
        self._read()
        return self._stdout.text()

    def stderr(self) -> str:
        """What the app printed there, without what the emulator did."""
        self._read()
        return "".join(line for line in self._stderr.text().splitlines(keepends=True) if not _EMULATOR_NOISE.match(line.rstrip("\n")))

    def log_problems(self) -> list[str]:
        """Why what was read isn't all that the app printed: what the host said of it, and the numbers of messages that Android's log didn't keep, which it drops under load."""
        return [*self._host.values()] + [f"Android's log lost the app's {name} message(s) {gap}, so an error may have gone unseen" for name, stream in (("output", self._stdout), ("error", self._stderr)) for gap in stream.missing]

    def follow(self, out: TextIO, err: TextIO) -> None:
        """Copies what the app prints to `out` and `err` as it arrives, until the app ends."""
        copied = {out: 0, err: 0}
        while True:
            # Asked first, so what the app printed last is still copied.
            running = self.running()
            for sink, text in ((out, self.stdout()), (err, self.stderr())):
                sink.write(text[copied[sink]:])
                sink.flush()
                copied[sink] = len(text)
            if not running:
                return
            time.sleep(0.3)

    def terminate(self) -> None:
        """Ends the app, which may have ended by itself."""
        self._device.shell(f"am force-stop {self.package}")

    def frozen(self) -> str | None:
        """What Android reports of the app not answering, or None while it hasn't."""
        log = self._device.shell(f"logcat -d -v brief -T {self._launched} -s ActivityManager:E", timeout=60)
        return log if f"ANR in {self.package}" in log else None

    def crash_report(self) -> str | None:
        """Why Android says the process ended, with the crash it logged, or None for one that ended by itself. Android writes both a moment after, so this waits for them."""
        deadline = time.monotonic() + _REPORT_WAIT
        while (reason := exit_reason(self._device.shell(f"dumpsys activity exit-info {self.package}"), self.pid)) is None:
            if time.monotonic() > deadline:
                return f"Android says nothing of how process {self.pid} ended"
            time.sleep(0.5)
        if reason.startswith(_KILLED_ITSELF):
            return None
        # The two halves of a crash come from other processes: the app's own report names it, and a native one's comes from crash_dump.
        crash = self._device.shell(f"logcat -b crash -d -v brief -T {self._launched}", timeout=60)
        return f"{reason}\n{crash}"


# How the app ends itself once its run is over (src/host-android-app/cs/GameApplication.cs), as dumpsys puts it.
_KILLED_ITSELF = "reason=2 (SIGNALED) subreason=0 (UNKNOWN) status=9"


def exit_reason(listed: str, pid: int) -> str | None:
    """How process `pid` ended, from `dumpsys activity exit-info`; None while it isn't listed."""
    for entry in listed.split("ApplicationExitInfo #")[1:]:
        flat = " ".join(entry.split())
        if f"pid={pid} " in flat and (found := re.search(r"reason=.*?status=\d+.*", flat)) is not None:
            return found[0]
    return None


def _pids(device: Device, package: str) -> list[str]:
    # pidof fails when there is none, which is an answer here.
    return device.shell(f"pidof {package} || true").split()


def start_command(package: str, arguments: list[str], fresh: bool) -> str:
    """The device's command that launches the app as its icon would, with `arguments` for the game; `fresh`, once an earlier run is ended. Raises LaunchError for an argument the device's command can't pass."""
    for argument in arguments:
        if "," in argument or argument.endswith("\\"):
            raise LaunchError(f"the argument {argument!r} can't be passed: Android's launch command separates arguments by commas, and joins two at a backslash")
    extra = ",".join(arguments)
    return " ".join(["am start -W", *(["-S"] if fresh else []), "-a android.intent.action.MAIN -c android.intent.category.LAUNCHER", *(["--esa", ARGUMENTS_EXTRA, shlex.quote(extra)] if arguments else []), "-n", f"{package}/{ACTIVITY}"])


def launch(device: Device, package: str, arguments: list[str]) -> RunningApp:
    """Starts an installed app afresh, with `arguments` for the game. Raises LaunchError when no process of it came, or for arguments that can't be passed."""
    launched = device.log_position()
    printed = device.shell(start_command(package, arguments, fresh=True))
    app = find(device, package, launched)
    if app is None:
        raise LaunchError(f"{package} never started: {printed.strip()}")
    return app


def find(device: Device, package: str, since: str) -> RunningApp | None:
    """The app's newest process of those that started since the log's position `since`, or None."""
    started = re.findall(rf"Start proc (\d+):{re.escape(package)}/", device.shell(f"logcat -d -v brief -T {since} -s ActivityManager:I", timeout=60))
    return RunningApp(device, package, int(started[-1]), since) if started else None
