"""Unit tests for the software Vulkan driver's provisioning (lib/softvulkan.py): finding a system lavapipe, its routes, the pinned install's checks and manifest, and the environment it hands children; and the ELF reading those checks stand on (lib/elf.py)."""

import json
import os
import platform
import sys
import tempfile
import unittest
from collections.abc import Callable
from unittest import mock

from lib import elf
from lib import provision
from lib import softvulkan
from lib.arch import Arch


class SystemIcd(unittest.TestCase):
    def test_this_machines_architecture_is_preferred(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            for name in ["lvp_icd.aaa_other.json", "lvp_icd.json", f"lvp_icd.{platform.machine()}.json", "radeon_icd.json"]:
                open(os.path.join(directory, name), "w").close()
            self.assertEqual(softvulkan.find_lavapipe_icd([directory]), os.path.join(directory, f"lvp_icd.{platform.machine()}.json"))

    def test_an_unsuffixed_manifest_is_found(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            open(os.path.join(directory, "lvp_icd.json"), "w").close()
            self.assertEqual(softvulkan.find_lavapipe_icd([os.path.join(directory, "absent"), directory]), os.path.join(directory, "lvp_icd.json"))

    def test_the_first_directory_holding_one_wins_as_the_loaders_search_order_does(self) -> None:
        with tempfile.TemporaryDirectory() as first, tempfile.TemporaryDirectory() as second:
            open(os.path.join(first, "lvp_icd.json"), "w").close()
            open(os.path.join(second, f"lvp_icd.{platform.machine()}.json"), "w").close()
            self.assertEqual(softvulkan.find_lavapipe_icd([first, second]), os.path.join(first, "lvp_icd.json"))

    def test_no_manifest_for_this_machine_is_none(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            for name in ["radeon_icd.json", "lvp_icd.aaa_other.json"]:
                open(os.path.join(directory, name), "w").close()
            self.assertIsNone(softvulkan.find_lavapipe_icd([directory]))


class _Repo(unittest.TestCase):
    """A repo holding a lock for every platform, and an environment of the test's own."""

    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory()
        self.addCleanup(self._temp.cleanup)
        self.repo = self._temp.name
        os.makedirs(os.path.join(self.repo, softvulkan.LOCK_DIR))
        for subdir in ["linux-64", "linux-aarch64"]:
            self.write_lock(subdir, ["@EXPLICIT", f"https://example.invalid/{subdir}/test-package-1.0-0.conda#sha256:{'0' * 64}"])
        environment = mock.patch.dict(os.environ)
        environment.start()
        self.addCleanup(environment.stop)
        for variable in [softvulkan.PINNED_ENV, softvulkan.ICD_ENV]:
            os.environ.pop(variable, None)
        softvulkan.lavapipe_artifact.cache_clear()
        self.addCleanup(softvulkan.lavapipe_artifact.cache_clear)

    def write_lock(self, subdir: str, lines: list[str]) -> None:
        with open(softvulkan.lock_path(self.repo, subdir), "w", encoding="utf-8") as handle:
            handle.write("\n".join(lines) + "\n")


class Locks(_Repo):
    def test_the_version_changes_with_any_lock_of_any_platform(self) -> None:
        before = softvulkan.lavapipe_artifact(self.repo).version
        softvulkan.lavapipe_artifact.cache_clear()
        self.write_lock("linux-aarch64", ["@EXPLICIT", f"https://example.invalid/linux-aarch64/test-package-1.0-1.conda#sha256:{'0' * 64}"])
        self.assertNotEqual(softvulkan.lavapipe_artifact(self.repo).version, before)

    def test_the_committed_locks_are_one_per_platform_each_of_the_pinned_mesa_with_patchelf(self) -> None:
        # A bump that forgets to relock fails here, as does a stray file the tools cache key would hash.
        repo = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..")
        lavapipe = {os.path.basename(softvulkan.lock_path(repo, subdir)) for subdir in softvulkan.SUBDIRS.values()}
        self.assertEqual({name for name in os.listdir(os.path.join(repo, softvulkan.LOCK_DIR)) if name != "vulkan-layer-linux-aarch64.txt"}, lavapipe)
        for subdir in softvulkan.SUBDIRS.values():
            names = [package.url.rsplit("/", 1)[-1] for package in provision.read_conda_lock(softvulkan.lock_path(repo, subdir))]
            self.assertTrue(any(name.startswith(f"mesa-lavapipe-{softvulkan.MESA}-") for name in names), subdir)
            self.assertTrue(any(name.startswith("patchelf-") for name in names), subdir)


class Routes(_Repo):
    def test_the_system_lavapipe_comes_first_unless_pinned(self) -> None:
        self.assertEqual([route.scope for route in softvulkan.routes(self.repo, None)], [provision.Scope.SYSTEM, provision.Scope.LOCAL, provision.Scope.USER])
        os.environ[softvulkan.PINNED_ENV] = "pinned"
        self.assertEqual([route.scope for route in softvulkan.routes(self.repo, None)], [provision.Scope.LOCAL, provision.Scope.USER])
        os.environ[softvulkan.PINNED_ENV] = "yes"
        with self.assertRaises(provision.Abort):
            softvulkan.routes(self.repo, None)

    def test_the_system_route_installs_only_through_a_package_manager_that_has_the_package(self) -> None:
        self.assertIsNotNone(softvulkan.routes(self.repo, "apt-get")[0].install)
        for manager in [None, "zypper"]:
            self.assertIsNone(softvulkan.routes(self.repo, manager)[0].install)

    def test_a_pinned_install_is_found_as_its_manifest(self) -> None:
        # As on Linux, the only platform the pinned lavapipe has a download for.
        platform_key = mock.patch.object(provision, "platform_key", return_value=("linux", Arch.X64))
        platform_key.start()
        self.addCleanup(platform_key.stop)
        artifact = softvulkan.lavapipe_artifact(self.repo)
        manifest = os.path.join(provision.local_root(self.repo), artifact.name, artifact.version, "buckminster_lvp_icd.json")
        os.makedirs(os.path.dirname(manifest))
        open(manifest, "w").close()
        local = next(route for route in softvulkan.routes(self.repo, None) if route.scope is provision.Scope.LOCAL)
        self.assertEqual(local.find(), manifest)


@unittest.skipUnless(sys.platform.startswith("linux"), "ELF is Linux's")
class ElfNeeded(unittest.TestCase):
    def test_a_real_library_names_libc(self) -> None:
        # The running Python's own binary, or its libpython: either is a dynamically linked ELF on Linux.
        self.assertIn("libc.so.6", elf.needed(os.path.realpath(sys.executable)))

    def test_a_file_that_isnt_elf_is_refused(self) -> None:
        with tempfile.NamedTemporaryFile(delete=False) as handle:
            handle.write(b"#!/bin/sh\n")
        self.addCleanup(os.remove, handle.name)
        with self.assertRaises(elf.ElfError):
            elf.needed(handle.name)


class _Libraries(unittest.TestCase):
    def libraries(self, graph: dict[str, list[str]]) -> str:
        """A directory holding a file for each library of `graph`, its name as its content."""
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        for name in graph:
            with open(os.path.join(temp.name, name), "w", encoding="utf-8") as handle:
                handle.write(name)
        return temp.name


class Closure(_Libraries):
    def test_it_is_every_library_reached_inside_the_install_with_glibcs_left_out(self) -> None:
        graph = {"libtest-driver.so": ["libtest-a.so", "libc.so.6"], "libtest-a.so": ["libtest-b.so", "libm.so.6"], "libtest-b.so": ["libtest-driver.so"], "libtest-unused.so": []}
        directory = self.libraries(graph)
        self.assertEqual(softvulkan.closure(directory, "libtest-driver.so", lambda path: graph[os.path.basename(path)]), (["libtest-a.so", "libtest-b.so"], []))

    def test_a_library_from_outside_is_reported_with_who_needs_it(self) -> None:
        graph = {"libtest-driver.so": ["libtest-a.so"], "libtest-a.so": ["libxml2.so.16", "libstdc++.so.6"]}
        directory = self.libraries(graph)
        self.assertEqual(softvulkan.closure(directory, "libtest-driver.so", lambda path: graph[os.path.basename(path)])[1], ["libtest-a.so needs libstdc++.so.6", "libtest-a.so needs libxml2.so.16"])


class Isolate(_Libraries):
    def _needed(self, graph: dict[str, list[str]]) -> Callable[[str], list[str]]:
        # What patchelf would leave a renamed library needing is the test's to fake; the original names are what isolate reads before rewriting.
        return lambda path: graph[os.path.basename(path).removesuffix(softvulkan.PRIVATE_SUFFIX)]

    def test_every_member_gets_a_private_name_and_every_reference_follows_it(self) -> None:
        graph = {"libtest-driver.so": ["libtest-a.so.1", "libc.so.6"], "libtest-a.so.1": ["libtest-b.so.2"], "libtest-b.so.2": []}
        directory = self.libraries(graph)
        commands: list[list[str]] = []
        softvulkan.isolate(directory, "libtest-driver.so", ["libtest-a.so.1", "libtest-b.so.2"], self._needed(graph), commands.append, "/test/patchelf")
        private_a, private_b = "libtest-a.so.1" + softvulkan.PRIVATE_SUFFIX, "libtest-b.so.2" + softvulkan.PRIVATE_SUFFIX
        self.assertEqual(sorted(os.listdir(directory)), sorted(["libtest-driver.so", private_a, private_b]))
        with open(os.path.join(directory, private_a), encoding="utf-8") as handle:
            self.assertEqual(handle.read(), "libtest-a.so.1")
        self.assertCountEqual(commands, [
            ["/test/patchelf", "--replace-needed", "libtest-a.so.1", private_a, os.path.join(directory, "libtest-driver.so")],
            ["/test/patchelf", "--set-soname", private_a, "--replace-needed", "libtest-b.so.2", private_b, os.path.join(directory, private_a)],
            ["/test/patchelf", "--set-soname", private_b, os.path.join(directory, private_b)],
        ])

    def test_a_member_reached_through_a_link_moves_its_file_and_drops_the_link(self) -> None:
        directory = self.libraries({"libtest-driver.so": [], "libtest-a.so.1.2.3": []})
        os.symlink("libtest-a.so.1.2.3", os.path.join(directory, "libtest-a.so.1"))
        graph = {"libtest-driver.so": ["libtest-a.so.1"], "libtest-a.so.1": []}
        softvulkan.isolate(directory, "libtest-driver.so", ["libtest-a.so.1"], self._needed(graph), lambda command: None, "/test/patchelf")
        self.assertEqual(sorted(os.listdir(directory)), ["libtest-a.so.1" + softvulkan.PRIVATE_SUFFIX, "libtest-driver.so"])
        self.assertFalse(os.path.islink(os.path.join(directory, "libtest-a.so.1" + softvulkan.PRIVATE_SUFFIX)))


class VulkanEnv(_Repo):
    def test_alone_children_see_the_resolved_driver_only_for_new_and_old_loaders(self) -> None:
        os.environ[softvulkan.ICD_ENV] = "/test/icd.json"
        env = softvulkan.vulkan_env_only({"VK_DRIVER_FILES": "/test/other.json", "TEST_KEEP": "1"})
        self.assertEqual((env["VK_DRIVER_FILES"], env["VK_ICD_FILENAMES"], env["TEST_KEEP"]), ("/test/icd.json", "/test/icd.json", "1"))

    def test_added_children_see_it_beside_the_machines_drivers_and_a_system_one_isnt_added_twice(self) -> None:
        os.environ[softvulkan.ICD_ENV] = "/test/icd.json"
        with mock.patch.object(softvulkan, "system_icd", return_value=None):
            env = softvulkan.vulkan_env_added({"VK_ADD_DRIVER_FILES": "/test/mine.json"})
        self.assertEqual(env["VK_ADD_DRIVER_FILES"], os.pathsep.join(["/test/icd.json", "/test/mine.json"]))
        self.assertNotIn("VK_DRIVER_FILES", env)
        with mock.patch.object(softvulkan, "system_icd", return_value="/test/icd.json"):
            self.assertEqual(softvulkan.vulkan_env_added({}), {})

    def test_without_a_resolved_driver_both_raise(self) -> None:
        for make in [softvulkan.vulkan_env_only, softvulkan.vulkan_env_added]:
            with self.assertRaises(RuntimeError):
                make({})


@unittest.skipUnless(sys.platform.startswith("linux"), "the software driver is provisioned on Linux only")
class MesaTempDir(unittest.TestCase):
    def setUp(self) -> None:
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.directory = os.path.join(temp.name, "test-mesa")

    def test_without_a_runtime_dir_it_is_made_for_this_user_alone(self) -> None:
        softvulkan.ensure_mesa_temp_dir({}, self.directory)
        self.assertEqual(os.stat(self.directory).st_mode & 0o777, 0o700)

    def test_an_empty_runtime_dir_is_none_as_mesa_reads_it(self) -> None:
        softvulkan.ensure_mesa_temp_dir({"XDG_RUNTIME_DIR": ""}, self.directory)
        self.assertTrue(os.path.isdir(self.directory))

    def test_one_already_there_is_kept(self) -> None:
        os.mkdir(self.directory)
        open(os.path.join(self.directory, "test-kept"), "w").close()
        softvulkan.ensure_mesa_temp_dir({}, self.directory)
        self.assertEqual(os.listdir(self.directory), ["test-kept"])

    def test_with_a_runtime_dir_mesa_never_uses_it_so_it_isnt_made(self) -> None:
        softvulkan.ensure_mesa_temp_dir({"XDG_RUNTIME_DIR": "/test/runtime"}, self.directory)
        self.assertFalse(os.path.exists(self.directory))


class Finish(_Repo):
    def _install(self) -> str:
        install = os.path.join(self.repo, "install")
        os.makedirs(os.path.join(install, "lib"))
        os.makedirs(os.path.join(install, "share", "vulkan", "icd.d"))
        open(os.path.join(install, "lib", "libvulkan_lvp.so"), "w").close()
        with open(os.path.join(install, "share", "vulkan", "icd.d", "lvp_icd.test.json"), "w", encoding="utf-8") as handle:
            json.dump({"file_format_version": "1.0.1", "ICD": {"library_path": "/test/build/prefix/lib/libvulkan_lvp.so", "api_version": "1.4.363", "library_arch": "64"}}, handle)
        return install

    def test_the_manifest_is_the_shipped_one_pointing_relatively_at_the_driver(self) -> None:
        install = self._install()
        with mock.patch.object(elf, "needed", return_value=["libc.so.6"]):
            softvulkan.finish_install(install)
        with open(os.path.join(install, "buckminster_lvp_icd.json"), encoding="utf-8") as handle:
            icd = json.load(handle)["ICD"]
        self.assertFalse(os.path.isabs(icd["library_path"]))
        self.assertTrue(os.path.isfile(os.path.join(install, icd["library_path"])))
        self.assertEqual((icd["api_version"], icd["library_arch"]), ("1.4.363", "64"))

    def test_the_window_systems_libraries_and_the_unwinder_stay_shared_and_the_rest_go_private(self) -> None:
        install = self._install()
        graph = {"libvulkan_lvp.so": ["libxcb.so.1", "libstdc++.so.6", "libtest-private.so.1", "libc.so.6"], "libxcb.so.1": [], "libstdc++.so.6": [], "libtest-private.so.1": []}
        for name in graph:
            open(os.path.join(install, "lib", name), "a").close()
        commands: list[list[str]] = []
        def needed(path: str) -> list[str]:
            return graph[os.path.basename(path).removesuffix(softvulkan.PRIVATE_SUFFIX)]

        with mock.patch.object(elf, "needed", side_effect=needed), mock.patch.object(softvulkan, "_run_checked", side_effect=commands.append):
            softvulkan.finish_install(install)
        self.assertEqual(sorted(os.listdir(os.path.join(install, "lib"))), sorted(["libvulkan_lvp.so", "libxcb.so.1", "libstdc++.so.6", "libtest-private.so.1" + softvulkan.PRIVATE_SUFFIX]))
        self.assertIn([os.path.join(install, "bin", "patchelf"), "--replace-needed", "libtest-private.so.1", "libtest-private.so.1" + softvulkan.PRIVATE_SUFFIX, os.path.join(install, "lib", "libvulkan_lvp.so")], commands)

    def test_an_install_missing_a_library_is_refused_without_a_manifest(self) -> None:
        install = self._install()
        with mock.patch.object(elf, "needed", return_value=["libtest-absent.so"]), self.assertRaises(provision.Abort):
            softvulkan.finish_install(install)
        self.assertFalse(os.path.exists(os.path.join(install, "buckminster_lvp_icd.json")))


if __name__ == "__main__":
    unittest.main()
