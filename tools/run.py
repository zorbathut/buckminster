"""Builds a project and runs it.

It builds what the project's executable for --target needs (not its tests), generates and builds the Buckminster project in <project-dir>, and runs it with the remaining arguments, on this desktop, in the iOS Simulator, on an Android emulator or on the Android phone plugged in. --configuration picks how much of it is debuggable (ARCHITECTURE.md "Build types") and --gpu-validation whether the graphics backend checks it (ARCHITECTURE.md "GPU validation"); all three go before <project-dir>, since everything after that goes to the game."""

import enum
import os
import subprocess
import sys

from lib import androidapp
from lib import androidemulator
from lib import androidphone
from lib import androidprocessor
from lib import androidsdk
from lib import buildguard
from lib import buildtargets
from lib import buildtype
from lib import cli
from lib import desktopsmoke
from lib import gpuvalidation
from lib import iosapp
from lib import matrix
from lib import projectgen
from lib import shadergen
from lib import simulator
from lib import toolchains
from lib import util
from lib import vocabulary


class Target(enum.Enum):
    """Where a project runs."""
    DESKTOP = "desktop"
    IOS_SIMULATOR = "ios-simulator"
    ANDROID_EMULATOR = "android-emulator"
    ANDROID_DEVICE = "android-device"


def _target_entries(host: matrix.Host) -> list[vocabulary.Entry[Target]]:
    return [
        vocabulary.Entry(Target.DESKTOP.value, Target.DESKTOP),
        vocabulary.Entry(Target.IOS_SIMULATOR.value, Target.IOS_SIMULATOR, unavailable=None if host.platform is matrix.Platform.MACOS else "it runs only on a Mac, with Xcode"),
        vocabulary.Entry(Target.ANDROID_EMULATOR.value, Target.ANDROID_EMULATOR, unavailable=None if androidsdk.supported() else androidsdk.LINUX_ONLY),
        vocabulary.Entry(Target.ANDROID_DEVICE.value, Target.ANDROID_DEVICE, unavailable=None if androidsdk.supported() else androidsdk.LINUX_ONLY),
    ]


_TARGET_NEEDS = {
    Target.DESKTOP: toolchains.RUN_DESKTOP | {toolchains.Need.GPU_VALIDATION},
    Target.IOS_SIMULATOR: toolchains.RUN_IOS_SIMULATOR,
    Target.ANDROID_EMULATOR: toolchains.RUN_ANDROID_EMULATOR,
    Target.ANDROID_DEVICE: toolchains.RUN_ANDROID_DEVICE,
}
# What this command resolves before it starts (toolchains.ensure_toolchains), of which a run takes its target's; `./tool.bat provision --resolve run` reads it too.
NEEDS = frozenset(need for needs in _TARGET_NEEDS.values() for need in needs)
# How much of this command holds the tree against killed builds (tools/lib/buildguard.py): the build, not the game.
BUILD_GUARD = buildguard.Scope.PHASES


PROJECT_DIR = cli.Positional("project-dir", "the directory holding the project's project.xml, relative to where you ran the tool", cli.text)
CONFIGURATION = cli.Option("--configuration", "type", f"how far down the game, the engine and third-party code the build is debuggable (default {buildtype.DEFAULT.value})", cli.Choices(buildtype.entries))
GPU_VALIDATION = cli.Option("--gpu-validation", "level", f"how much the graphics backend checks the game's GPU use (default {gpuvalidation.Level.OFF.value})", cli.Choices(gpuvalidation.entries))
TARGET = cli.Option("--target", "target", f"where to run it (default {Target.DESKTOP.value})", cli.Choices(_target_entries, refuse_unavailable=True))
GAME_ARGS = cli.Tail("game-args", "passed to the game's executable (--headless, for one)")
CLI = cli.Command(doc=__doc__, arguments=(PROJECT_DIR, TARGET, CONFIGURATION, GPU_VALIDATION, GAME_ARGS), installs=True)


def run(arguments: cli.Arguments) -> None:
    invocation_dir = os.environ.get("BUCKMINSTER_INVOCATION_DIR")
    if invocation_dir is None:
        raise RuntimeError("BUCKMINSTER_INVOCATION_DIR is not set -- run this via ./tool.bat run, which records the directory it was invoked from")
    project_dir = os.path.abspath(os.path.join(invocation_dir, arguments[PROJECT_DIR]))
    target = arguments[TARGET] or Target.DESKTOP
    build_type = arguments[CONFIGURATION] or buildtype.DEFAULT
    if target is not Target.DESKTOP and build_type is not buildtype.DEFAULT:
        print(f"Error: --target {target.value} builds only {buildtype.DEFAULT.value} apps so far; leave --configuration out")
        sys.exit(1)
    validation = arguments[GPU_VALIDATION] or gpuvalidation.Level.OFF
    if target in (Target.ANDROID_EMULATOR, Target.ANDROID_DEVICE) and validation is not gpuvalidation.Level.OFF:
        print("Error: nothing puts the Vulkan validation layer into an Android app yet; leave --gpu-validation out (wgpu's own checks still run)")
        sys.exit(1)
    tc = toolchains.ensure_toolchains(gpuvalidation.needs(_TARGET_NEEDS[target], validation))
    gpuvalidation.apply(validation, tc)
    if target is Target.IOS_SIMULATOR:
        try:
            _run_ios_simulator(project_dir, tc, validation, arguments[GAME_ARGS])
        except simulator.SimulatorError as error:
            print(f"Error: {error}")
            sys.exit(1)
        return
    if target in (Target.ANDROID_EMULATOR, Target.ANDROID_DEVICE):
        try:
            (_run_android_emulator if target is Target.ANDROID_EMULATOR else _run_android_device)(project_dir, tc, arguments[GAME_ARGS])
        except (androidemulator.DeviceError, androidphone.PhoneError, androidapp.LaunchError) as error:
            print(f"Error: {error}")
            sys.exit(1)
        return
    # What the desktop executable needs from scons (buildtargets.desktop_targets); its own dotnet build then builds the engine assemblies it references, and nothing a desktop run doesn't use (the project's tests, the wasm hosts).
    with buildguard.guard(tc.cargo):
        # Inside the guard, so the children see its token (buildguard.ENV_TOKEN).
        env = toolchains.tool_env(tc)
        util.run(["scons", *buildtargets.desktop_targets(build_type)], cwd=util.repo_root(), env=env)
        buildguard.record_project(project_dir)
        try:
            properties = build_type.msbuild_properties(projectgen.plan(project_dir, util.repo_root()).desktop_project, util.repo_root())
            layout = projectgen.build_desktop(project_dir, util.repo_root(), tc.dotnet, shadergen.ShaderTools(cargo=tc.cargo, dxc=tc.dxc, engine_root=util.repo_root()), properties)
            dll = projectgen.executable(layout, util.repo_root(), tc.dotnet, properties)
        except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError) as error:
            print(f"Error: {error}")
            sys.exit(1)
    command = [tc.dotnet, dll, *arguments[GAME_ARGS]]
    print("Executing: " + " ".join(command))
    # The project's own directory as cwd: that's where a project's relative paths (future assets) are rooted.
    sys.exit(subprocess.run(command, cwd=project_dir).returncode)


def _run_ios_simulator(project_dir: str, tc: toolchains.Toolchains, validation: gpuvalidation.Level, game_args: list[str]) -> None:
    """Builds the project's app and runs it on a simulator of the run's own, until the app ends or the user interrupts, printing what it prints."""
    with simulator.for_run():
        with buildguard.guard(tc.cargo):
            util.run(["scons", *buildtargets.IOS_SIMULATOR_TARGETS], cwd=util.repo_root(), env=toolchains.tool_env(tc))
            buildguard.record_project(project_dir)
            try:
                layout = iosapp.build(project_dir, util.repo_root(), tc.dotnet, shadergen.ShaderTools(cargo=tc.cargo, dxc=tc.dxc, engine_root=util.repo_root()))
            except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError) as error:
                print(f"Error: {error}")
                sys.exit(1)
        device = simulator.wait_booted()
        device.show()
        device.install(iosapp.app_path(layout))
        app = device.launch(iosapp.bundle_id(layout), game_args, gpuvalidation.variables(validation, matrix.Platform.MACOS, None, {}), os.path.join(os.path.dirname(iosapp.app_path(layout)), "run"))
        print(f"Launched {layout.name} on the simulator {device.udid}; Ctrl+C ends it")
        app.follow(sys.stdout, sys.stderr)
        if desktopsmoke.sentinel_ticks(app.stdout()) is None:
            print(f"{layout.name} ended without shutting down; looking for a crash report...")
            print(app.crash_report() or "macOS wrote none")
            sys.exit(1)


def _run_android_emulator(project_dir: str, tc: toolchains.Toolchains, game_args: list[str]) -> None:
    """Builds the project's app and runs it on an emulator of the run's own, in a window, until the app ends or the user interrupts, printing what it prints."""
    with androidemulator.for_run(tc.android_sdk, window=True):
        layout = _build_android(project_dir, tc, androidprocessor.EMULATOR)
        with androidemulator.turn() as device:
            device.install(androidapp.app_path(layout, androidprocessor.EMULATOR))
            _follow_android(device, layout, game_args, "the Android emulator")


def _run_android_device(project_dir: str, tc: toolchains.Toolchains, game_args: list[str]) -> None:
    """Builds the project's app and runs it on the phone plugged in, as on the emulator."""
    # Asked for first, so a phone that isn't ready is told of before the build.
    with androidphone.connected(tc.android_build_sdk) as phone:
        layout = _build_android(project_dir, tc, androidprocessor.PHONE)
        phone.install(androidapp.app_path(layout, androidprocessor.PHONE))
        print(f"{layout.name} is on the phone, and stays there until you delete it")
        _follow_android(phone, layout, game_args, f"the phone {phone.serial}")


def _build_android(project_dir: str, tc: toolchains.Toolchains, processor: androidprocessor.Processor) -> projectgen.Layout:
    with buildguard.guard(tc.cargo):
        util.run(["scons", *buildtargets.android_targets(processor)], cwd=util.repo_root(), env=toolchains.tool_env(tc))
        buildguard.record_project(project_dir)
        try:
            return androidapp.build(project_dir, util.repo_root(), androidapp.Tools(tc.dotnet, tc.android_build_sdk, tc.jdk), processor, shadergen.ShaderTools(cargo=tc.cargo, dxc=tc.dxc, engine_root=util.repo_root()))
        except (projectgen.ProjectError, projectgen.ProjectBuildError, shadergen.ShaderError) as error:
            print(f"Error: {error}")
            sys.exit(1)


def _follow_android(device: androidapp.Device, layout: projectgen.Layout, game_args: list[str], where: str) -> None:
    app = androidapp.launch(device, projectgen.app_id(layout.executable), game_args)
    print(f"Launched {layout.name} on {where}; Ctrl+C ends it")
    try:
        app.follow(sys.stdout, sys.stderr)
    finally:
        app.terminate()
    for problem in app.log_problems():
        print(f"warning: {problem}")
    if desktopsmoke.sentinel_ticks(app.stdout()) is None:
        print(f"{layout.name} ended without shutting down; asking Android why...")
        print(app.crash_report() or "it ended itself")
        sys.exit(1)


if __name__ == "__main__":
    cli.main(CLI, run)
