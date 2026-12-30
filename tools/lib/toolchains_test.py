"""Unit tests for the toolchain resolution rules: per-command needs, the download tables, Chrome's dependency lists, and the probe order for Node, rustup and .NET (against fake executables)."""

# pyright: reportPrivateUsage=false

import contextlib
import io
import json
import ntpath
import os
import re
import stat
import struct
import sys
import tempfile
import unittest
from unittest import mock

from lib import androidprocessor
from lib import androidsdk
from lib import provision
from lib import softvulkan
from lib import toolchains
from lib import util
from lib import xsession
from lib.arch import Arch

_PLATFORMS = {("linux", Arch.X64), ("linux", Arch.ARM64), ("windows", Arch.X64), ("windows", Arch.ARM64), ("darwin", Arch.X64), ("darwin", Arch.ARM64)}


class Needs(unittest.TestCase):
    def test_a_build_never_pulls_in_the_browser_or_the_smoke(self) -> None:
        self.assertFalse(toolchains.BUILD & {toolchains.Need.CHROME, toolchains.Need.WINDOWED_SMOKE, toolchains.Need.NODE})

    def test_commands_resolve_what_their_subcommands_need(self) -> None:
        # test's tail runs check and api (a build); test-all runs the build and a static-check row; neither may leave resolution, or a prompt, to a subprocess after its own work.
        self.assertTrue(toolchains.BUILD | toolchains.CHECK <= toolchains.TEST)
        # A desktop run never links wasm, so it never provisions the web provider.
        self.assertNotIn(toolchains.Need.EMDAWNWEBGPU, toolchains.RUN_DESKTOP)
        self.assertTrue(toolchains.RUN_DESKTOP < toolchains.BUILD)
        test_all = toolchains.command_needs("test-all")
        assert test_all is not None
        self.assertTrue(toolchains.TEST <= test_all)

    def test_every_command_resolves_its_own_needs(self) -> None:
        # NEEDS is what `provision --resolve` reads for the remote test worker, so it must be what the command itself resolves.
        tools = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        for name in sorted(os.listdir(tools)):
            if not name.endswith(".py") or name == "provision.py":
                continue
            with open(os.path.join(tools, name), encoding="utf-8") as f:
                source = f.read()
            needs = toolchains.command_needs(name[:-3])
            if "ensure_toolchains(" in source:
                self.assertIsNotNone(needs, f"tools/{name} resolves toolchains but declares no NEEDS")
                # test-all alone resolves a share of its rows' needs instead (the selection's, and in a child one row's), within NEEDS by construction (NEEDS is the union over every row). gpuvalidation.needs only takes away (the layers, at off), so its forms stay within too.
                selection_form = source.count("ensure_toolchains(gpuvalidation.needs(matrix.toolchain_needs(") if name == "test-all.py" else 0
                own_form = source.count("ensure_toolchains(NEEDS)") + source.count("ensure_toolchains(gpuvalidation.needs(NEEDS, ")
                # run resolves its target's share, NEEDS being the union over its targets.
                selection_form += source.count("ensure_toolchains(gpuvalidation.needs(_TARGET_NEEDS[target], ") if name == "run.py" else 0
                # As does export.
                selection_form += source.count("ensure_toolchains(_target_needs(target))") if name == "export.py" else 0
                self.assertEqual(source.count("ensure_toolchains("), own_form + selection_form, f"tools/{name} must resolve exactly its NEEDS")
            else:
                self.assertIsNone(needs, f"tools/{name} declares NEEDS it never resolves")

    def test_reading_an_undeclared_toolchain_raises(self) -> None:
        tc = toolchains.Toolchains({toolchains.Need.RUST: "cargo"})
        self.assertEqual(tc.cargo, "cargo")
        with self.assertRaises(RuntimeError):
            _ = tc.chrome


class AndroidNeeds(unittest.TestCase):
    def test_a_machine_is_readied_without_them_until_it_can_have_them(self) -> None:
        needs = toolchains.ANDROID_NEEDS | {toolchains.Need.NODE}
        with mock.patch("sys.stdout", new_callable=io.StringIO) as out:
            with mock.patch.object(androidsdk, "unusable", return_value=None):
                self.assertEqual(toolchains.without_unusable_android(needs), needs)
            self.assertEqual(out.getvalue(), "")
            with mock.patch.object(androidsdk, "unusable", return_value="not accepted yet"):
                self.assertEqual(toolchains.without_unusable_android(needs), {toolchains.Need.NODE})
            self.assertIn("not accepted yet", out.getvalue())


class DownloadTables(unittest.TestCase):
    def test_both_of_coverlets_halves_are_the_same_version(self) -> None:
        # The suites' collector and the app runs' would otherwise count one line two ways in one report.
        with open(os.path.join(util.repo_root(), "src", "Buckminster.Tests.props"), encoding="utf-8") as handle:
            self.assertIn(f'<PackageReference Include="coverlet.MTP" Version="{toolchains.COVERLET.version}"', handle.read())

    def test_node_chrome_and_emdawnwebgpu_cover_every_supported_platform(self) -> None:
        # No row runs Chrome on Windows, where Google builds it for x64 only.
        for artifact, missing in ((toolchains.NODE, set[tuple[str, Arch]]()), (toolchains.CHROME, {("windows", Arch.ARM64)}), (toolchains.EMDAWNWEBGPU, set[tuple[str, Arch]]())):
            self.assertEqual(set(artifact.assets), _PLATFORMS - missing, artifact.name)
            for asset in artifact.assets.values():
                assert isinstance(asset, provision.Asset), artifact.name
                self.assertIn(artifact.version, asset.url)

    def test_firefox_covers_the_platforms_the_engine_tests_on(self) -> None:
        # Mozilla publishes macOS only as an installer image, which the provisioner can't unpack.
        self.assertEqual(set(toolchains.FIREFOX.assets), {key for key in _PLATFORMS if key[0] != "darwin"})
        for asset in toolchains.FIREFOX.assets.values():
            assert isinstance(asset, provision.Asset)
            self.assertIn(toolchains.FIREFOX.version, asset.url)

    def test_wgpu_native_urls_carry_the_pin(self) -> None:
        artifact = toolchains.wgpu_native_artifact()
        self.assertEqual(set(artifact.assets), _PLATFORMS)
        for asset in artifact.assets.values():
            assert isinstance(asset, provision.Asset)
            self.assertIn(f"/download/{artifact.version}/", asset.url)

    def test_the_simulators_wgpu_native_is_the_same_release(self) -> None:
        artifact = toolchains.wgpu_native_ios_simulator_artifact()
        self.assertEqual(artifact.version, toolchains.wgpu_native_artifact().version)
        self.assertNotEqual(artifact.name, toolchains.wgpu_native_artifact().name)
        for asset in artifact.assets.values():
            assert isinstance(asset, provision.Asset)
            self.assertIn(f"/{artifact.version}/", asset.url)
            self.assertIn("simulator", asset.url)

    def test_androids_wgpu_natives_are_the_same_release_and_apart(self) -> None:
        artifacts = [toolchains.wgpu_native_android_artifact(processor) for processor in androidprocessor.ALL]
        self.assertEqual(len({artifact.name for artifact in artifacts}), len(artifacts))
        for processor, artifact in zip(androidprocessor.ALL, artifacts, strict=True):
            self.assertEqual(artifact.version, toolchains.wgpu_native_artifact().version)
            for asset in artifact.assets.values():
                assert isinstance(asset, provision.Asset)
                self.assertIn(f"/{artifact.version}/", asset.url)
                self.assertIn(processor.arch, asset.url)

    def test_the_vulkan_layer_is_pinned_for_linux_and_windows(self) -> None:
        # No sudo for the layer (owner, 2026-12-20): every platform with Vulkan provisions it, at the pinned SDK version.
        artifact = toolchains._VULKAN_LAYER
        self.assertEqual(set(artifact.assets), {key for key in _PLATFORMS if key[0] != "darwin"})
        assert artifact.sha256 is not None
        urls: list[str] = []
        for (system, _), asset in artifact.assets.items():
            if isinstance(asset, provision.CondaLock):
                (package,) = provision.read_conda_lock(asset.lock)
                self.assertIn(f"/vulkan-validation-layers-{artifact.version}-", package.url)
                continue
            assert isinstance(asset, provision.Asset), "the layer is downloaded, neither built nor installed by a program whose license someone must accept"
            if system == "windows":
                self.assertTrue(asset.url.startswith("https://conda.anaconda.org/conda-forge/"), asset.url)
            self.assertIn(artifact.version, asset.url)
            self.assertRegex(artifact.sha256(asset.url), "^[0-9a-f]{64}$")
            urls.append(asset.url)
        self.assertEqual(len({artifact.sha256(url) for url in urls}), len(urls))

    def test_condas_layer_manifest_is_pointed_at_its_library(self) -> None:
        with tempfile.TemporaryDirectory() as install:
            manifest = os.path.join(install, "share", "vulkan", "explicit_layer.d", "VkLayer_khronos_validation.json")
            os.makedirs(os.path.dirname(manifest))
            with open(manifest, "w", encoding="utf-8") as handle:
                json.dump({"layer": {"name": "test-layer", "library_path": "libVkLayer_khronos_validation.so"}}, handle)
            with self.assertRaises(provision.Abort):
                toolchains._finish_conda_layer(install)
            os.makedirs(os.path.join(install, "lib"))
            library = os.path.join(install, "lib", "libVkLayer_khronos_validation.so")
            open(library, "w").close()
            toolchains._finish_conda_layer(install)
            with open(manifest, encoding="utf-8") as handle:
                layer = json.load(handle)["layer"]
            self.assertEqual(layer["name"], "test-layer")
            # A path with a directory in it: the loader takes that from the manifest's own, and searches the system for a bare name.
            self.assertEqual(os.path.normpath(os.path.join(os.path.dirname(manifest), layer["library_path"])), library)
            self.assertTrue(os.path.dirname(layer["library_path"]))

    def test_the_sdk_installs_from_global_jsons_feature_band(self) -> None:
        self.assertEqual(toolchains.dotnet_channel('{"sdk": {"version": "10.0.100", "rollForward": "latestPatch"}}'), "10.0.1xx")
        self.assertEqual(toolchains.dotnet_channel('{"sdk": {"version": "11.0.203", "rollForward": "latestPatch"}}'), "11.0.2xx")
        with self.assertRaises(provision.Abort):
            toolchains.dotnet_channel('{"sdk": {"version": "10.0.100", "rollForward": "latestFeature"}}')


class ChromeDependencies(unittest.TestCase):
    def test_deb_deps_become_first_alternative_package_names(self) -> None:
        deps = "ca-certificates\nlibasound2 (>= 1.0.17)\nlibcurl3-gnutls | libcurl3-nss | libcurl4\nlibgtk-3-0 (>= 3.9.10) | libgtk-4-1\n\n"
        self.assertEqual(toolchains.chrome_deb_packages(deps), ("ca-certificates", "libasound2", "libcurl3-gnutls", "libgtk-3-0"))

    def test_rpm_deps_become_first_alternative_capabilities(self) -> None:
        deps = "(libcurl.so()(64bit) or libcurl-gnutls.so.4()(64bit))\nca-certificates\nlibX11.so.6()(64bit)\n"
        self.assertEqual(toolchains.chrome_rpm_capabilities(deps), ("libcurl.so()(64bit)", "ca-certificates", "libX11.so.6()(64bit)"))


def _fake_executable(path: str, script: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        handle.write("#!/bin/sh\n" + script)
    os.chmod(path, os.stat(path).st_mode | stat.S_IXUSR)


@unittest.skipUnless(sys.platform.startswith("linux"), "the fakes are shell scripts")
class Probes(unittest.TestCase):
    """Resolution order against fake executables on a PATH and HOME of the test's own."""

    def setUp(self) -> None:
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = temp.name
        self.bin = os.path.join(self.root, "bin")
        os.makedirs(self.bin)
        self.home = os.path.join(self.root, "home")
        os.makedirs(self.home)
        self.repo = os.path.join(self.root, "repo")
        os.makedirs(self.repo)
        # Only the fakes: their shebang names /bin/sh absolutely, and a system dir on PATH could hold a real rustup, node or dotnet.
        environment = {"PATH": self.bin, "HOME": self.home, "XDG_CACHE_HOME": os.path.join(self.home, ".cache")}
        for variable in ("CARGO_HOME", "RUSTUP_HOME", "DOTNET_ROOT"):
            environment[variable] = ""
        patcher = mock.patch.dict(os.environ, environment)
        patcher.start()
        self.addCleanup(patcher.stop)
        for variable in ("CARGO_HOME", "RUSTUP_HOME", "DOTNET_ROOT"):
            del os.environ[variable]
        quiet = mock.patch("sys.stdout", new_callable=io.StringIO)
        quiet.start()
        self.addCleanup(quiet.stop)
        self.session = provision.Session(self.repo, interactive=False, assume_yes=False, ask=lambda prompt: "", run=lambda command: 1)

    def test_a_v24_node_on_path_is_used(self) -> None:
        _fake_executable(os.path.join(self.bin, "node"), "echo v24.1.0\n")
        with mock.patch.object(provision, "resolve_artifact", side_effect=AssertionError("installed")):
            self.assertEqual(toolchains._ensure_node(self.session), os.path.join(self.bin, "node"))

    def test_another_node_major_gets_the_provisioned_one_ahead_on_path(self) -> None:
        _fake_executable(os.path.join(self.bin, "node"), "echo v22.1.0\n")
        installed = os.path.join(self.root, "installed")
        with mock.patch.object(provision, "resolve_artifact", return_value=installed):
            node = toolchains._ensure_node(self.session)
        self.assertEqual(node, os.path.join(installed, provision.artifact_asset(toolchains.NODE).probe))
        self.assertEqual(os.environ["PATH"].split(os.pathsep)[0], os.path.dirname(node))

    def test_an_existing_rustup_is_used_and_nothing_is_installed(self) -> None:
        _fake_executable(os.path.join(self.bin, "rustup"), "")
        _fake_executable(os.path.join(self.bin, "cargo"), "")
        with mock.patch.object(toolchains, "_install_rustup", side_effect=AssertionError("installed")):
            self.assertEqual(toolchains._ensure_cargo(self.session), os.path.join(self.bin, "cargo"))
        self.assertNotIn("RUSTUP_HOME", os.environ)

    def test_a_local_rustup_runs_with_rustup_home_only(self) -> None:
        rustup_home, cargo_home = toolchains._local_rust_homes(self.repo)
        _fake_executable(os.path.join(cargo_home, "bin", "rustup"), "")
        _fake_executable(os.path.join(cargo_home, "bin", "cargo"), "")
        self.assertEqual(toolchains._ensure_cargo(self.session), os.path.join(cargo_home, "bin", "cargo"))
        self.assertEqual(os.environ["RUSTUP_HOME"], rustup_home)
        self.assertNotIn("CARGO_HOME", os.environ)
        # cargo runs rustc by name: the proxies must be on PATH.
        self.assertEqual(os.environ["PATH"].split(os.pathsep)[0], os.path.join(cargo_home, "bin"))

    def test_no_rustup_installs_one_locally(self) -> None:
        rustup_home, cargo_home = toolchains._local_rust_homes(self.repo)

        def install(homes: dict[str, str]) -> None:
            self.assertEqual(homes, {"RUSTUP_HOME": rustup_home, "CARGO_HOME": cargo_home})
            _fake_executable(os.path.join(cargo_home, "bin", "rustup"), "")
            _fake_executable(os.path.join(cargo_home, "bin", "cargo"), "")

        with mock.patch.object(toolchains, "_install_rustup", side_effect=install):
            self.assertEqual(toolchains._ensure_cargo(self.session), os.path.join(cargo_home, "bin", "cargo"))

    def test_building_dxc_takes_a_cxx_compiler_where_rust_takes_a_c_one(self) -> None:
        _fake_executable(os.path.join(self.bin, "gcc"), "")
        self.assertTrue(toolchains._COMPILER.present())
        self.assertFalse(toolchains._CXX_COMPILER.present())
        _fake_executable(os.path.join(self.bin, "g++"), "")
        self.assertTrue(toolchains._CXX_COMPILER.present())

    def _on_an_arm64_windows_machine(self) -> None:
        """Everything but the fakes' own OS: this machine runs x64 programs too, and is ARM64."""
        for patcher in (mock.patch.object(toolchains, "_emulates_x64", return_value=True), mock.patch.object(Arch, "current", return_value=Arch.ARM64)):
            patcher.start()
            self.addCleanup(patcher.stop)

    def test_a_rustup_for_another_architecture_is_passed_over_for_a_local_one(self) -> None:
        self._on_an_arm64_windows_machine()
        rustup_home, cargo_home = toolchains._local_rust_homes(self.repo)
        # Every rustup answers from the settings in its RUSTUP_HOME, and the user's say x64.
        answer = f'[ "$RUSTUP_HOME" = "{rustup_home}" ] && echo Default host: aarch64-pc-windows-msvc || echo Default host: x86_64-pc-windows-msvc\n'
        _fake_executable(os.path.join(self.bin, "rustup"), answer)
        _fake_executable(os.path.join(self.bin, "cargo"), "")

        def install(homes: dict[str, str]) -> None:
            _fake_executable(os.path.join(homes["CARGO_HOME"], "bin", "rustup"), answer)
            _fake_executable(os.path.join(homes["CARGO_HOME"], "bin", "cargo"), "")

        with mock.patch.object(toolchains, "_install_rustup", side_effect=install):
            self.assertEqual(toolchains._ensure_cargo(self.session), os.path.join(cargo_home, "bin", "cargo"))
        self.assertEqual(os.environ["RUSTUP_HOME"], rustup_home)
        # Ahead of the other one's proxies, which cargo would otherwise launch rustc through.
        self.assertEqual(os.environ["PATH"].split(os.pathsep)[0], os.path.join(cargo_home, "bin"))
        # A child of this run, with the environment it left, finds the same one.
        with mock.patch.object(toolchains, "_install_rustup", side_effect=AssertionError("installed")):
            self.assertEqual(toolchains._ensure_cargo(self.session), os.path.join(cargo_home, "bin", "cargo"))

    def test_an_existing_rustup_that_builds_for_this_machine_is_used(self) -> None:
        self._on_an_arm64_windows_machine()
        _fake_executable(os.path.join(self.bin, "rustup"), "echo Default host: aarch64-pc-windows-msvc\n")
        _fake_executable(os.path.join(self.bin, "cargo"), "")
        with mock.patch.object(toolchains, "_install_rustup", side_effect=AssertionError("installed")):
            self.assertEqual(toolchains._ensure_cargo(self.session), os.path.join(self.bin, "cargo"))

    def test_a_dotnet_for_another_architecture_is_passed_over_for_a_local_one(self) -> None:
        self._on_an_arm64_windows_machine()
        self._fake_dotnet(self.bin, workload=True)
        local = os.path.join(provision.local_root(self.repo), "dotnet")

        def install(target: str) -> None:
            self._fake_dotnet(target, workload=True)

        def built(program: str) -> bool:
            return not program.startswith(self.bin)

        with mock.patch.object(toolchains, "_built_for_this_machine", side_effect=built), mock.patch.object(toolchains, "_install_dotnet", side_effect=install):
            self.assertEqual(toolchains._ensure_dotnet(self.session), os.path.join(local, "dotnet"))

    def test_a_users_own_dotnet_for_another_architecture_is_left_alone_under_a_user_wide_preference(self) -> None:
        self._on_an_arm64_windows_machine()
        user = self._fake_dotnet(os.path.join(self.home, ".dotnet"), workload=True)
        local = os.path.join(provision.local_root(self.repo), "dotnet")

        def built(program: str) -> bool:
            return program != user

        def install(target: str) -> None:
            self._fake_dotnet(target, workload=True)

        with mock.patch.dict(os.environ, {provision.SCOPE_ENV: provision.Scope.USER.value}), mock.patch.object(toolchains, "_built_for_this_machine", side_effect=built), mock.patch.object(toolchains, "_install_dotnet", side_effect=install):
            session = provision.Session.from_environment(self.repo)
            self.assertTrue(session.installs_user_wide())
            self.assertEqual(toolchains._ensure_dotnet(session), os.path.join(local, "dotnet"))

    def test_a_program_that_isnt_a_native_one_isnt_this_machines(self) -> None:
        # An x86 .NET (Program Files (x86)), and a script named as one: passed over, not a crash.
        x86 = bytearray(256)
        x86[0:2] = b"MZ"
        struct.pack_into("<I", x86, 0x3C, 128)
        x86[128:134] = b"PE\0\0\x4c\x01"
        arm64 = bytes(x86[:132]) + b"\x64\xaa" + bytes(x86[134:])
        path = os.path.join(self.root, "program")
        for data, ours in ((bytes(x86), False), (b"@echo off", False), (b"", False), (arm64, True)):
            with open(path, "wb") as handle:
                handle.write(data)
            with self.subTest(data=data[:4]), mock.patch.object(toolchains, "_emulates_x64", return_value=True), mock.patch.object(Arch, "current", return_value=Arch.ARM64):
                self.assertEqual(toolchains._built_for_this_machine(path), ours)

    def test_where_nothing_is_emulated_whatever_is_found_is_this_machines(self) -> None:
        with mock.patch.object(toolchains, "_emulates_x64", return_value=False):
            self.assertTrue(toolchains._built_for_this_machine(os.path.join(self.root, "absent")))

    def test_a_wgpu_native_installed_for_another_architecture_is_refused(self) -> None:
        # Its library is named alike in both, so the install's probe can't tell.
        self._on_an_arm64_windows_machine()
        with mock.patch.object(provision, "resolve_artifact", return_value=self.root), mock.patch.object(toolchains, "_wgpu_header_mismatches", return_value=[]):
            with mock.patch.object(toolchains, "_built_for_this_machine", return_value=False), self.assertRaises(provision.Abort):
                toolchains._ensure_wgpu_native(self.session)
            with mock.patch.object(toolchains, "_built_for_this_machine", return_value=True):
                self.assertEqual(toolchains._ensure_wgpu_native(self.session), self.root)

    def test_a_local_rustup_for_another_architecture_is_refused(self) -> None:
        self._on_an_arm64_windows_machine()
        _, cargo_home = toolchains._local_rust_homes(self.repo)
        _fake_executable(os.path.join(cargo_home, "bin", "rustup"), "echo Default host: x86_64-pc-windows-msvc\n")
        _fake_executable(os.path.join(cargo_home, "bin", "cargo"), "")
        with self.assertRaises(provision.Abort):
            toolchains._ensure_cargo(self.session)

    def test_a_dotnet_for_another_architecture_where_ours_would_go_is_refused(self) -> None:
        self._on_an_arm64_windows_machine()
        self._fake_dotnet(os.path.join(provision.local_root(self.repo), "dotnet"), workload=True)
        with mock.patch.object(toolchains, "_built_for_this_machine", return_value=False), self.assertRaises(provision.Abort):
            toolchains._ensure_dotnet(self.session)

    def _fake_dotnet(self, directory: str, workload: bool) -> str:
        """A dotnet that satisfies global.json; `workload install` records the workload beside it, so a later `workload list` reports it."""
        path = os.path.join(directory, "dotnet")
        marker = os.path.join(directory, "has-wasm-tools")
        if workload:
            os.makedirs(directory, exist_ok=True)
            open(marker, "w").close()
        _fake_executable(path, f'case "$1 $2" in "--version "*) echo 10.0.112;; "workload list") [ -e "{marker}" ] && echo "wasm-tools  10.0.105  SDK 10.0.100"; true;; "workload install") : > "{marker}";; esac\n')
        return path

    def test_a_user_dotnet_with_the_workload_is_used_and_linked_where_sdk_paths_looks(self) -> None:
        user = self._fake_dotnet(os.path.join(self.home, ".dotnet"), workload=True)
        with mock.patch.object(toolchains, "_install_dotnet", side_effect=AssertionError("installed")):
            self.assertEqual(toolchains._ensure_dotnet(self.session), user)
        link = os.path.join(provision.local_root(self.repo), "dotnet")
        self.assertEqual(os.path.realpath(link), os.path.realpath(os.path.dirname(user)))
        self.assertEqual(os.environ["DOTNET_ROOT"], os.path.realpath(os.path.dirname(user)))

    def test_a_fresh_sdk_gets_its_workload_under_the_same_lock(self) -> None:
        # The install takes the local root's lock, and the workload install inside it takes it again; this hung before the lock was re-entrant.
        local_dir = os.path.join(provision.local_root(self.repo), "dotnet")

        def install(target: str) -> None:
            self._fake_dotnet(target, workload=False)

        with mock.patch.object(toolchains, "_install_dotnet", side_effect=install):
            chosen = toolchains._ensure_dotnet(self.session)
        self.assertEqual(chosen, os.path.join(local_dir, "dotnet"))
        self.assertTrue(toolchains._has_wasm_workload(chosen))

    @unittest.skipIf(sys.platform != "win32" and os.geteuid() == 0, "root writes through 0o555")
    def test_a_root_owned_sdk_without_the_workload_is_passed_over_for_a_local_one(self) -> None:
        system = os.path.join(self.root, "system")
        self._fake_dotnet(system, workload=False)
        os.symlink(os.path.join(system, "dotnet"), os.path.join(self.bin, "dotnet"))
        os.chmod(system, 0o555)
        self.addCleanup(os.chmod, system, 0o755)
        local_dir = os.path.join(provision.local_root(self.repo), "dotnet")
        def install(target: str) -> None:
            self._fake_dotnet(target, workload=True)

        with mock.patch.object(toolchains, "_install_dotnet", side_effect=install):
            self.assertEqual(toolchains._ensure_dotnet(self.session), os.path.join(local_dir, "dotnet"))


class RustupLock(unittest.TestCase):
    # With Windows' path rules on every platform: a checkout on one drive and the user's rustup on another, as GitHub's Windows runner has them.
    @mock.patch.object(os, "path", ntpath)
    def test_a_toolchain_on_another_drive_is_added_to_under_the_user_wide_lock(self) -> None:
        session = provision.Session(r"D:\checkout", interactive=False, assume_yes=False)
        for sysroot, root in ((r"C:\Users\someone\.rustup\toolchains\1.0", provision.user_cache_root()), (r"D:\checkout\.tools\rustup\toolchains\1.0", provision.local_root(session.repo))):
            with self.subTest(sysroot=sysroot), mock.patch.object(session, "lock", return_value=contextlib.nullcontext()) as lock:
                toolchains._rustup_add(session, r"C:\Users\someone\.cargo\bin\cargo.exe", sysroot, [], present=lambda: True)
                lock.assert_called_once_with(root)


class RemoteTestImage(unittest.TestCase):
    def test_the_image_carries_every_static_apt_prerequisite(self) -> None:
        # Jobs never install packages (build/Dockerfile), so the image must carry what the provisioner would install. Chrome's libraries are derived from its download, not listed statically, and aren't covered here.
        dockerfile = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "build", "Dockerfile")
        with open(dockerfile, encoding="utf-8") as f:
            listed = {word for line in f if not line.lstrip().startswith("#") for word in line.split()}
        for prerequisite in [toolchains._COMPILER, softvulkan.VULKAN_LOADER, toolchains._firefox_libraries("firefox")] + ([toolchains._LIBUDEV] if toolchains._LIBUDEV is not None else []) + xsession.PREREQUISITES:
            for package in prerequisite.packages.get("apt-get", ()):
                self.assertIn(package, listed, f"{prerequisite.name}'s apt package {package} isn't in build/Dockerfile")

    def test_the_image_renders_on_the_pinned_lavapipe_never_a_system_one(self) -> None:
        # Its native goldens must see the rasterizer CI's do, so no system lavapipe is in it, and the tool is told never to use one.
        dockerfile = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "build", "Dockerfile")
        with open(dockerfile, encoding="utf-8") as f:
            lines = [line for line in f if not line.lstrip().startswith("#")]
        listed = {word for line in lines for word in line.split()}
        for package in softvulkan.LAVAPIPE_SYSTEM.packages["apt-get"]:
            self.assertNotIn(package, listed)
        self.assertIn(f"{softvulkan.PINNED_ENV}=pinned", listed)

    def test_the_worker_collects_every_failure_dump_directory(self) -> None:
        # build/worker.py returns failure dumps by directory name; a dump directory named anything else would silently never come back.
        root = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..")
        with open(os.path.join(root, "build", "worker.py"), encoding="utf-8") as f:
            collected = set(re.findall(r'"([a-z]+-failures)"', f.read()))
        written: set[str] = set()
        for directory, sources in ((os.path.join(root, "tools"), (".py",)), (os.path.join(root, "src"), (".cs", ".py", ".rs"))):
            for walked, subdirs, files in os.walk(directory):
                subdirs[:] = [name for name in subdirs if name not in ("target", "bin", "obj", ".venv", "node_modules")]
                for name in files:
                    if name.endswith(sources) and not name.endswith("_test.py"):
                        with open(os.path.join(walked, name), encoding="utf-8", errors="replace") as f:
                            written |= set(re.findall(r'"([a-z]+-failures)"', f.read()))
        self.assertTrue(written, "found no dump directory names; the sweep looks in the wrong places")
        self.assertLessEqual(written, collected)


if __name__ == "__main__":
    unittest.main()
