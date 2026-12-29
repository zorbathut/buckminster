"""An iOS Simulator app of a project (projectgen's generated iOS executable): built here whole, since Xcode's own build system has no part in it. The bundle is the launcher (src/launcher-ios), Info.plist, managed/, which is what `dotnet publish` made of the project with the engine's native libraries beside the assemblies, and the license notices. It is for this machine's simulator alone: unsigned beyond what the linker does, with a placeholder id and without the project's icon. The engine's C# suite for the simulator is put together the same way, as a plain program (build_test_host)."""

import glob
import os
import plistlib
import shutil
import subprocess

from lib import cargodirs
from lib import notices
from lib import projectgen
from lib import shadergen

# The oldest iOS an app says it runs on; src/webgpu-sys's wgpu-native is built for older.
MINIMUM_IOS = "17.0"
_MANAGED_DIR = "managed"
_NATIVE_LIBRARIES = ("libbuckminster.dylib", "libwgpu_native.dylib")


def bundle_id(layout: projectgen.Layout) -> str:
    return projectgen.app_id(layout.executable)


# Either way up, which iPhones without a home button ignore for portrait.
_ORIENTATIONS = {
    "landscape": ["UIInterfaceOrientationLandscapeLeft", "UIInterfaceOrientationLandscapeRight"],
    "portrait": ["UIInterfaceOrientationPortrait", "UIInterfaceOrientationPortraitUpsideDown"],
}


def info_plist(layout: projectgen.Layout) -> dict[str, object]:
    return {
        "CFBundleIdentifier": bundle_id(layout),
        "CFBundleExecutable": layout.executable,
        "CFBundleName": layout.name,
        "CFBundleDisplayName": projectgen.development_name(layout.name),
        "CFBundlePackageType": "APPL",
        "CFBundleVersion": str(layout.app.build or 1),
        "CFBundleShortVersionString": layout.app.version or "1.0",
        "LSRequiresIPhoneOS": True,
        "MinimumOSVersion": MINIMUM_IOS,
        # Without one iOS letterboxes the app as if it were made for the first iPhones.
        "UILaunchScreen": {},
        # iOS 27 refuses an app without scenes. One scene, since the engine has one window and starts once a process; its delegate is named in code (src/host-ios/rust/app.rs).
        "UIApplicationSceneManifest": {"UIApplicationSupportsMultipleScenes": False},
        **({"UISupportedInterfaceOrientations": _ORIENTATIONS[layout.app.orientation]} if layout.app.orientation is not None else {}),
    }


def app_path(layout: projectgen.Layout) -> str:
    return os.path.join(layout.project_dir, projectgen.GENERATED_DIR, "ios-app", f"{layout.executable}.app")


def add_native(out_dir: str, native_dir: str, executable: str) -> None:
    """Puts the engine's native half around `out_dir`'s managed/, which `dotnet publish` has filled: its libraries inside, and beside it the launcher, named `executable`."""
    managed = os.path.join(out_dir, _MANAGED_DIR)
    # The runtime pack ships these for whoever links the runtime into their executable.
    for archive in glob.glob(os.path.join(managed, "*.a")):
        os.remove(archive)
    for library in _NATIVE_LIBRARIES:
        shutil.copy2(os.path.join(native_dir, library), managed)
    shutil.copy2(os.path.join(native_dir, notices.IOS_LAUNCHER), os.path.join(out_dir, executable))


def assemble(layout: projectgen.Layout, native_dir: str) -> None:
    """Puts the app's own parts around managed/, which `dotnet publish` has filled."""
    app = app_path(layout)
    add_native(app, native_dir, layout.executable)
    with open(os.path.join(app, "Info.plist"), "wb") as handle:
        plistlib.dump(info_plist(layout), handle)


def build(project_dir: str, engine_root: str, dotnet: str, shader_tools: shadergen.ShaderTools) -> projectgen.Layout:
    """Generates a project's glue, compiles its shaders and builds its app (app_path), which the engine's native half for it (buildtargets.IOS_SIMULATOR_TARGETS) must precede. Raises as projectgen.build does."""
    layout = projectgen.prepare(project_dir, engine_root, shader_tools)
    app = app_path(layout)
    # Whole each time, so nothing an earlier build put there stays.
    if os.path.lexists(app):
        shutil.rmtree(app)
    command = [dotnet, "publish", layout.ios_project, "-c", "Debug", "-o", os.path.join(app, _MANAGED_DIR)]
    print("Executing: " + " ".join(command))
    # cwd in the engine, as projectgen's own builds.
    code = subprocess.run(command, cwd=engine_root).returncode
    if code != 0:
        raise projectgen.ProjectBuildError(f"building {project_dir} for the iOS Simulator failed (dotnet exit {code}; its errors are above)")
    native_dir = cargodirs.ios_simulator_dir(engine_root)
    assemble(layout, native_dir)
    extensions = projectgen.msbuild_properties(layout.ios_project, engine_root, dotnet, ["-p:Configuration=Debug"], ["MSBuildProjectExtensionsPath"])["MSBuildProjectExtensionsPath"]
    try:
        notices.write_output(app, extensions, f"{layout.executable} (iOS Simulator build)", engine=notices.native_notices_path(native_dir), game=layout.notices)
    except notices.NoticesError as error:
        raise projectgen.ProjectError(str(error)) from error
    return layout


def build_test_host(engine_root: str, dotnet: str) -> str | None:
    """Builds the engine's C# suite for the simulator (src/test-ios) and returns the program that runs it, or None when it didn't build, the errors printed. No app: the suite needs no screen, and a program started by itself hands back its exit code, which an app can't. buildtargets.IOS_TEST_HOST_TARGETS must precede it."""
    # In the tree, whose files the tests that name its sources look for.
    out_dir = os.path.join(cargodirs.target_dir(engine_root), "ios-tests")
    if os.path.lexists(out_dir):
        shutil.rmtree(out_dir)
    project = os.path.join(engine_root, "src", "test-ios", "cs", "Buckminster.Tests.Ios.csproj")
    command = [dotnet, "publish", project, "-c", "Debug", f"-p:BuckminsterTestRuntime={projectgen.IOS_RUNTIME_IDENTIFIER}", "-o", os.path.join(out_dir, _MANAGED_DIR)]
    print("Executing: " + " ".join(command))
    if subprocess.run(command, cwd=engine_root).returncode != 0:
        return None
    executable = "buckminster-tests"
    add_native(out_dir, cargodirs.ios_simulator_dir(engine_root), executable)
    return os.path.join(out_dir, executable)
