"""Unit tests for buildguard: the marker's life through normal ends, failures, Ctrl-C and a killed process; tiered recovery over a fixture tree; the build-dir refusal; the tree lock and nesting; and the meta-test that every tool command declares its scope."""

import contextlib
import glob
import io
import json
import ntpath
import os
import re
import subprocess
import sys
import tempfile
import threading
import types
import unittest
from collections.abc import Generator
from unittest import mock

from lib import buildguard
from lib import cargodirs
from lib import provision
from lib import util

_BOOT = "boot-a"
_TOOLS = os.path.join(util.repo_root(), "tools")


class _FakePlatform:
    def __init__(self, boot: str) -> None:
        self.boot = boot
        self.synced: list[list[str]] = []
        # Whether the marker still existed at each sync, which the finish ordering depends on.
        self.marker_at_sync: list[bool] = []
        self.synced_all = 0
        self.marker = ""

    def platform(self) -> buildguard.Platform:
        return buildguard.Platform(boot=lambda: self.boot, sync=self._sync, sync_all=self._sync_all)

    def _sync_all(self) -> None:
        self.synced_all += 1

    def _sync(self, paths: list[str]) -> None:
        self.synced.append(paths)
        self.marker_at_sync.append(os.path.exists(self.marker))


def _touch(path: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        handle.write("x")


@contextlib.contextmanager
def _fixture() -> Generator[str]:
    """A tree shaped like the engine's: a tracked csproj with obj/ and bin/, a demo project with generated glue, FFI codegen output, cargo's target dir, and user files recovery must spare."""
    with tempfile.TemporaryDirectory() as directory:
        tree = os.path.realpath(os.path.join(directory, "tree"))
        os.makedirs(tree)
        subprocess.run(["git", "init", "-q"], cwd=tree, check=True)
        _touch(os.path.join(tree, "src", "core", "cs", "Buckminster.Core.csproj"))
        subprocess.run(["git", "add", "-A"], cwd=tree, check=True)
        for path in (
            "src/core/cs/obj/Debug/Buckminster.Core.dll",
            "src/core/cs/bin/Debug/Buckminster.Core.dll",
            "src/core/cs/Ffi/Generated/Exports.g.cs",
            "src/core/cs/Buckminster.Core.csproj.user",
            "src/target/debug/libbuckminster.so",
            "demo/game/project.xml",
            "demo/game/.buckminster/desktop/bin/Game.dll",
            ".vs/settings.json",
            ".idea/workspace.xml",
        ):
            _touch(os.path.join(tree, path))
        old = os.environ.pop(buildguard.ENV_TOKEN, None)
        try:
            yield tree
        finally:
            os.environ.pop(buildguard.ENV_TOKEN, None)
            if old is not None:
                os.environ[buildguard.ENV_TOKEN] = old


def _marker(tree: str) -> str:
    return os.path.join(tree, buildguard.STATE_DIR, "unfinished")


def _plant_marker(tree: str, boot: object, projects: list[str]) -> None:
    os.makedirs(os.path.join(tree, buildguard.STATE_DIR), exist_ok=True)
    with open(_marker(tree), "w", encoding="utf-8") as handle:
        json.dump({"boot": boot, "command": "./tool.bat build", "projects": projects}, handle)


# What cargo reports for a config with {workspace-path-hash}: two throwaway workspaces get dirs of their own.
_OWN_PROBES = (os.path.normpath("/cache/0a/1b"), os.path.normpath("/cache/2c/3d"))


def _cargo(build_dir: buildguard.BuildDir, probes: tuple[str, str]) -> buildguard.CargoQueries:
    return buildguard.CargoQueries(resolve=lambda: build_dir, probe=lambda: probes, trybuild=lambda: [])


_NO_BUILD_DIR = _cargo(buildguard.BuildDir(path=None, problem=None), _OWN_PROBES)


def _guard(tree: str, fake: _FakePlatform, cargo: buildguard.CargoQueries) -> contextlib.AbstractContextManager[None]:
    fake.marker = _marker(tree)
    return buildguard.guard_tree(tree, "./tool.bat test", fake.platform(), cargo)


class MarkerTests(unittest.TestCase):
    def test_a_normal_end_syncs_then_removes_the_marker(self) -> None:
        with _fixture() as tree:
            fake = _FakePlatform(_BOOT)
            with contextlib.redirect_stdout(io.StringIO()), _guard(tree, fake, _NO_BUILD_DIR):
                with open(_marker(tree), encoding="utf-8") as handle:
                    self.assertEqual(json.load(handle)["boot"], _BOOT)
                with open(os.path.join(tree, buildguard.STATE_DIR, "holder"), encoding="utf-8") as handle:
                    self.assertIn(str(os.getpid()), handle.read())
            self.assertFalse(os.path.exists(_marker(tree)))
            self.assertEqual(fake.marker_at_sync, [True], "the outputs must reach disk before the marker goes")

    def test_a_failed_step_or_an_exception_is_a_finished_run(self) -> None:
        for raised in (SystemExit(1), RuntimeError("a bug of ours")):
            with self.subTest(raised=type(raised).__name__), _fixture() as tree:
                with self.assertRaises(type(raised)), contextlib.redirect_stdout(io.StringIO()), _guard(tree, _FakePlatform(_BOOT), _NO_BUILD_DIR):
                    raise raised
                self.assertFalse(os.path.exists(_marker(tree)))

    def test_ctrl_c_or_a_termination_keeps_the_marker(self) -> None:
        """Ctrl-C, test-all's SIGTERM handler, a backstop kill or a child killed by a signal: what was writing may be torn."""
        for raised in (KeyboardInterrupt(), util.Terminated("test-all: SIGTERM")):
            with self.subTest(raised=type(raised).__name__), _fixture() as tree:
                with self.assertRaises(type(raised)), contextlib.redirect_stdout(io.StringIO()), _guard(tree, _FakePlatform(_BOOT), _NO_BUILD_DIR):
                    raise raised
                self.assertTrue(os.path.exists(_marker(tree)))

    def test_a_nested_run_cut_short_keeps_the_outer_runs_marker(self) -> None:
        """A row child killed mid-publish ends the parent normally; the nested guard's note is what keeps the marker."""
        with _fixture() as tree:
            fake = _FakePlatform(_BOOT)
            with contextlib.redirect_stdout(io.StringIO()):
                with _guard(tree, fake, _NO_BUILD_DIR):
                    with self.assertRaises(util.Terminated), _guard(tree, fake, _NO_BUILD_DIR):
                        raise util.Terminated(137)
                self.assertTrue(os.path.exists(_marker(tree)))
                # The next run recovers, and its own normal end then clears the marker.
                with _guard(tree, fake, _NO_BUILD_DIR):
                    pass
            self.assertFalse(os.path.exists(_marker(tree)))
            self.assertFalse(os.path.exists(os.path.join(tree, "src/core/cs/obj")))

    @unittest.skipIf(sys.platform == "win32", "a POSIX signal")
    def test_a_child_killed_by_a_signal_is_a_termination_not_a_failure(self) -> None:
        with contextlib.redirect_stdout(io.StringIO()), self.assertRaises(util.Terminated):
            util.run(["sh", "-c", "kill -9 $$"])

    def test_a_killed_process_keeps_the_marker(self) -> None:
        with _fixture() as tree:
            script = (
                "import sys, time\n"
                f"sys.path.insert(0, {_TOOLS!r})\n"
                "from lib import buildguard\n"
                f"platform = buildguard.Platform(boot=lambda: {_BOOT!r}, sync=lambda paths: None, sync_all=lambda: None)\n"
                f"with buildguard.guard_tree({tree!r}, 'child', platform, buildguard.CargoQueries(resolve=lambda: buildguard.BuildDir(path=None, problem=None), probe=lambda: ('a', 'b'), trybuild=lambda: [])):\n"
                "    print('in', flush=True)\n"
                "    time.sleep(60)\n"
            )
            # The base interpreter, not the venv's: on Windows the venv's python.exe is a launcher that runs the real interpreter as a child of its own, so killing it would leave that child, which holds the lock, to die later through the launcher's job object, racing the fixture's delete (WinError 32). The guard's imports are stdlib only (test_remote_test pins that).
            child = subprocess.Popen([getattr(sys, "_base_executable", sys.executable), "-c", script], stdout=subprocess.PIPE, text=True)
            try:
                self.assertEqual(child.stdout.readline().strip() if child.stdout else "", "in")
            finally:
                child.kill()
                child.wait()
                if child.stdout:
                    child.stdout.close()
            self.assertTrue(os.path.exists(_marker(tree)))


class RecoveryTests(unittest.TestCase):
    def _assert_spared_user_files(self, tree: str) -> None:
        for path in (".vs/settings.json", ".idea/workspace.xml", "src/core/cs/Buckminster.Core.csproj.user", "src/core/cs/Buckminster.Core.csproj"):
            self.assertTrue(os.path.exists(os.path.join(tree, path)), path)

    def test_a_killed_run_clears_msbuild_and_generated_outputs_but_keeps_cargos(self) -> None:
        with _fixture() as tree:
            _plant_marker(tree, _BOOT, [])
            with contextlib.redirect_stdout(io.StringIO()) as out, _guard(tree, _FakePlatform(_BOOT), _NO_BUILD_DIR):
                pass
            for path in ("src/core/cs/obj", "src/core/cs/bin", "src/core/cs/Ffi/Generated", "demo/game/.buckminster"):
                self.assertFalse(os.path.exists(os.path.join(tree, path)), path)
            self.assertTrue(os.path.exists(os.path.join(tree, "src/target/debug/libbuckminster.so")))
            self._assert_spared_user_files(tree)
            self.assertIn("killed", out.getvalue())

    def test_a_crash_also_clears_cargos_outputs_and_build_dirs(self) -> None:
        with _fixture() as tree:
            cache = os.path.join(os.path.dirname(tree), "cache")
            # As cargo resolves {workspace-path-hash} under a shared prefix.
            build_dir = os.path.join(cache, "9f", "21e7410019387e")
            trybuild_dir = os.path.join(cache, "51", "0c4b2e9d1a7f36")
            for directory in (build_dir, *(cargodirs.separate_build_dir(build_dir, name) for name in cargodirs.SEPARATE), trybuild_dir):
                _touch(os.path.join(directory, "debug", "incremental", "x"))
            _plant_marker(tree, "boot-before-the-crash", [])
            cargo = buildguard.CargoQueries(resolve=lambda: buildguard.BuildDir(path=build_dir, problem=None), probe=lambda: _OWN_PROBES, trybuild=lambda: [trybuild_dir])
            with contextlib.redirect_stdout(io.StringIO()) as out, _guard(tree, _FakePlatform(_BOOT), cargo):
                pass
            for path in ("src/target", "src/core/cs/obj", "demo/game/.buckminster"):
                self.assertFalse(os.path.exists(os.path.join(tree, path)), path)
            self.assertEqual(glob.glob(os.path.join(cache, "**", "x"), recursive=True), [])
            self._assert_spared_user_files(tree)
            self.assertIn("went down", out.getvalue())

    def test_tree_csprojs_use_the_platforms_separator(self) -> None:
        # Under Windows' path rules on any host: git lists paths with '/', and a root built by gluing one onto the tree prints with mixed separators in the recovery list.
        with _fixture() as tree:
            with mock.patch.object(buildguard, "os", types.SimpleNamespace(path=ntpath)):
                csprojs = buildguard._tree_csprojs(tree)  # pyright: ignore[reportPrivateUsage]
            self.assertEqual(csprojs, [ntpath.join(tree, "src", "core", "cs", "Buckminster.Core.csproj")])

    def test_a_torn_marker_counts_as_a_crash(self) -> None:
        with _fixture() as tree:
            os.makedirs(os.path.join(tree, buildguard.STATE_DIR))
            with open(_marker(tree), "wb") as handle:
                handle.write(b"\0" * 16)
            with contextlib.redirect_stdout(io.StringIO()), _guard(tree, _FakePlatform(_BOOT), _NO_BUILD_DIR):
                pass
            self.assertFalse(os.path.exists(os.path.join(tree, "src/target")))

    def test_an_external_project_the_dead_run_built_is_recovered(self) -> None:
        with _fixture() as tree:
            game = os.path.join(os.path.dirname(tree), "game")
            for path in ("project.xml", "Game.csproj", "obj/Debug/Game.dll", "tests/Unit/Game.Tests.csproj", "tests/Unit/bin/Game.Tests.dll", ".buckminster/Project.props"):
                _touch(os.path.join(game, path))
            fake = _FakePlatform(_BOOT)
            with contextlib.redirect_stdout(io.StringIO()):
                with self.assertRaises(KeyboardInterrupt), _guard(tree, fake, _NO_BUILD_DIR):
                    buildguard.record_project(game)
                    raise KeyboardInterrupt
                with _guard(tree, fake, _NO_BUILD_DIR):
                    pass
            for path in ("obj", "tests/Unit/bin", ".buckminster"):
                self.assertFalse(os.path.exists(os.path.join(game, path)), path)
            self.assertTrue(os.path.exists(os.path.join(game, "Game.csproj")))

    def test_a_tracked_file_under_an_output_root_stops_recovery(self) -> None:
        with _fixture() as tree:
            _touch(os.path.join(tree, "src/core/cs/bin/keep.txt"))
            subprocess.run(["git", "add", "-f", "src/core/cs/bin/keep.txt"], cwd=tree, check=True)
            _plant_marker(tree, _BOOT, [])
            with self.assertRaises(buildguard.GuardError), contextlib.redirect_stdout(io.StringIO()), _guard(tree, _FakePlatform(_BOOT), _NO_BUILD_DIR):
                pass
            self.assertTrue(os.path.exists(os.path.join(tree, "src/core/cs/bin/keep.txt")))

    def test_a_project_is_recorded_once(self) -> None:
        with _fixture() as tree:
            game = os.path.join(os.path.dirname(tree), "game")
            os.makedirs(game)
            with contextlib.redirect_stdout(io.StringIO()), _guard(tree, _FakePlatform(_BOOT), _NO_BUILD_DIR):
                buildguard.record_project(game)
                buildguard.record_project(os.path.join(game, "."))
                with open(_marker(tree), encoding="utf-8") as handle:
                    self.assertEqual(json.load(handle)["projects"], [os.path.realpath(game)])

    def test_record_project_outside_a_guard_is_a_bug(self) -> None:
        with _fixture(), self.assertRaises(RuntimeError):
            buildguard.record_project("/nowhere")

    def test_boot_times_match_within_the_tolerance(self) -> None:
        self.assertTrue(buildguard.same_boot(1000.0, 1030.0))
        self.assertFalse(buildguard.same_boot(1000.0, 1100.0))
        self.assertFalse(buildguard.same_boot("1000", 1000.0))
        self.assertTrue(buildguard.same_boot("id", "id"))


class BuildDirTests(unittest.TestCase):
    def test_only_the_workspaces_own_build_dir_is_deleted(self) -> None:
        # As cargo resolves {workspace-path-hash}: the probes decide.
        buildguard.check_build_dir("/werk/buckminster", "/cache/9f/21e7410019387e", _OWN_PROBES)
        # A literal path, or one climbing out of the workspace: the config gives other workspaces the same dir.
        with self.assertRaises(buildguard.GuardError):
            buildguard.check_build_dir("/werk/buckminster", "/cache/shared", ("/cache/shared", "/cache/shared"))
        # build-dir = "{workspace-root}" or a dir above the checkout: deleting it would delete the sources.
        for sources in ("/werk/buckminster/src", "/werk"):
            with self.subTest(build_dir=sources), self.assertRaises(buildguard.GuardError):
                buildguard.check_build_dir("/werk/buckminster", sources, _OWN_PROBES)

    def test_a_build_dir_recovery_cant_clear_stops_it_before_anything_is_deleted(self) -> None:
        def failing_probe() -> tuple[str, str]:
            raise cargodirs.MetadataError("cargo metadata failed")

        def failing_probe_dirs() -> list[str]:
            raise cargodirs.MetadataError("cargo metadata failed")

        with _fixture() as tree:
            _plant_marker(tree, "boot-before-the-crash", [])
            cache = os.path.join(os.path.dirname(tree), "cache")
            for name, cargo in [
                ("holds the sources", _cargo(buildguard.BuildDir(path=os.path.dirname(tree), problem=None), _OWN_PROBES)),
                ("shared", _cargo(buildguard.BuildDir(path=cache, problem=None), (cache, cache))),
                ("unknown", _cargo(buildguard.BuildDir(path=None, problem="cargo metadata failed"), _OWN_PROBES)),
                ("unprobeable", buildguard.CargoQueries(resolve=lambda: buildguard.BuildDir(path=cache, problem=None), probe=failing_probe, trybuild=lambda: [])),
                ("trybuild's unknown", buildguard.CargoQueries(resolve=lambda: buildguard.BuildDir(path=cache, problem=None), probe=lambda: _OWN_PROBES, trybuild=failing_probe_dirs)),
            ]:
                with self.subTest(name), self.assertRaises(buildguard.GuardError), contextlib.redirect_stdout(io.StringIO()), _guard(tree, _FakePlatform(_BOOT), cargo):
                    pass
                self.assertTrue(os.path.exists(os.path.join(tree, "src/target")))
                self.assertTrue(os.path.exists(_marker(tree)))

    def test_an_unknown_build_dir_flushes_everything_at_the_end(self) -> None:
        with _fixture() as tree:
            fake = _FakePlatform(_BOOT)
            with contextlib.redirect_stdout(io.StringIO()), _guard(tree, fake, _cargo(buildguard.BuildDir(path=None, problem="cargo metadata failed"), _OWN_PROBES)):
                pass
            self.assertEqual(fake.synced_all, 1)

    def test_cargo_is_asked_only_by_the_outermost_run_and_probed_only_to_recover(self) -> None:
        asked: list[str] = []

        def resolve() -> buildguard.BuildDir:
            asked.append("resolve")
            return buildguard.BuildDir(path="/cache/9f/21e7410019387e", problem=None)

        def probe() -> tuple[str, str]:
            asked.append("probe")
            return _OWN_PROBES

        with _fixture() as tree:
            cargo = buildguard.CargoQueries(resolve=resolve, probe=probe, trybuild=lambda: [])
            with contextlib.redirect_stdout(io.StringIO()), _guard(tree, _FakePlatform(_BOOT), cargo), _guard(tree, _FakePlatform(_BOOT), cargo):
                pass
            self.assertEqual(asked, ["resolve"])

    def test_cargo_failing_leaves_the_build_dir_unknown_and_a_moved_target_dir_is_refused(self) -> None:
        env = {name: value for name, value in os.environ.items() if name not in ("CARGO_BUILD_BUILD_DIR", "CARGO_TARGET_DIR", "CARGO_BUILD_TARGET_DIR")}
        unknown = buildguard.resolve_build_dir(util.repo_root(), "cargo", {**env, "CARGO_BUILD_BUILD_DIR": "/x/{no-such-template}"})
        self.assertIsNone(unknown.path)
        self.assertIn("no-such-template", unknown.problem or "")
        with tempfile.TemporaryDirectory() as elsewhere, self.assertRaises(buildguard.GuardError):
            buildguard.resolve_build_dir(util.repo_root(), "cargo", {**env, "CARGO_TARGET_DIR": elsewhere})


class LockTests(unittest.TestCase):
    def test_a_second_run_waits_for_the_first(self) -> None:
        with _fixture() as tree:
            os.makedirs(os.path.join(tree, buildguard.STATE_DIR))
            script = (
                "import sys\n"
                f"sys.path.insert(0, {_TOOLS!r})\n"
                "from lib import filelock\n"
                f"handle = open({os.path.join(tree, buildguard.STATE_DIR, 'lock')!r}, 'a+b')\n"
                "filelock.acquire(handle, wait=True)\n"
                "print('held', flush=True)\n"
                "sys.stdin.readline()\n"
            )
            holder = subprocess.Popen([sys.executable, "-c", script], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
            entered = threading.Event()
            output = io.StringIO()

            def second() -> None:
                with contextlib.redirect_stdout(output), _guard(tree, _FakePlatform(_BOOT), _NO_BUILD_DIR):
                    entered.set()

            try:
                self.assertEqual(holder.stdout.readline().strip() if holder.stdout else "", "held")
                waiter = threading.Thread(target=second)
                waiter.start()
                self.assertFalse(entered.wait(1.0), "the second run entered while the first held the tree")
                if holder.stdin:
                    holder.stdin.write("release\n")
                    holder.stdin.flush()
                waiter.join(30)
                self.assertTrue(entered.is_set())
                self.assertIn("waiting", output.getvalue())
            finally:
                holder.wait()
                for stream in (holder.stdin, holder.stdout):
                    if stream:
                        stream.close()

    def test_a_nested_run_in_the_same_tree_runs_inside_the_outer_guard(self) -> None:
        with _fixture() as tree:
            fake = _FakePlatform(_BOOT)
            with contextlib.redirect_stdout(io.StringIO()), _guard(tree, fake, _NO_BUILD_DIR):
                with _guard(tree, fake, _NO_BUILD_DIR):
                    self.assertTrue(os.path.exists(_marker(tree)))
                self.assertTrue(os.path.exists(_marker(tree)), "the nested guard's end isn't the run's")
                self.assertEqual(os.environ.get(buildguard.ENV_TOKEN), tree)
            self.assertIsNone(os.environ.get(buildguard.ENV_TOKEN))


class CommandScopeTests(unittest.TestCase):
    def test_every_command_declares_its_scope_and_guards_accordingly(self) -> None:
        """A command that writes outputs without the guard leaves a killed run's outputs trusted; one declared NONE that guards anyway is misdeclared."""
        for path in sorted(glob.glob(os.path.join(_TOOLS, "*.py"))):
            with self.subTest(command=os.path.basename(path)), open(path, encoding="utf-8") as handle:
                source = handle.read()
                declared = re.search(r"^BUILD_GUARD = buildguard\.Scope\.(WHOLE|PHASES|NONE)$", source, re.M)
                self.assertIsNotNone(declared, "declares no BUILD_GUARD")
                guards = "buildguard.guard(" in source
                self.assertEqual(guards, declared is not None and declared.group(1) != "NONE")


class CoverageTests(unittest.TestCase):
    def test_ignored_output_outside_every_root_is_reported(self) -> None:
        with _fixture() as tree:
            with open(os.path.join(tree, ".gitignore"), "w", encoding="utf-8") as handle:
                handle.write("**/bin\n**/obj\n/src/target\n.buckminster/\n.vs\n.idea\n*.csproj.user\nsrc/*/cs/**/Generated/\n/stray-output/\n")
            _touch(os.path.join(tree, "stray-output", "nested", "x"))
            self.assertEqual(buildguard.uncovered_outputs(tree), ["stray-output/"])

    def test_claude_codes_files_are_never_outputs_whatever_they_are_called(self) -> None:
        with _fixture() as tree:
            with open(os.path.join(tree, ".gitignore"), "w", encoding="utf-8") as handle:
                handle.write("**/.claude/test-session.lock\n**/.claude/test-mailbox/\n/stray-output/\n")
            _touch(os.path.join(tree, ".claude", "test-session.lock"))
            _touch(os.path.join(tree, ".claude", "test-mailbox", "x"))
            # Beside a source: git lists a directory of nothing but ignored files as itself.
            _touch(os.path.join(tree, "src", "test-nested", "test-source.cs"))
            _touch(os.path.join(tree, "src", "test-nested", ".claude", "test-session.lock"))
            _touch(os.path.join(tree, "stray-output", "x"))
            self.assertEqual(buildguard.uncovered_outputs(tree), ["stray-output/"])

    def test_test_alls_exports_are_ignored_and_neither_reported_nor_recovered(self) -> None:
        # The repository's own .gitignore, which must ignore the folder; the export refuses a folder recovery deletes (export.check_out_dir).
        with _fixture() as tree:
            with open(os.path.join(util.repo_root(), ".gitignore"), encoding="utf-8") as source, open(os.path.join(tree, ".gitignore"), "w", encoding="utf-8") as handle:
                handle.write(source.read())
            export_dir = os.path.join(tree, buildguard.TEST_EXPORTS, "export-web-release")
            _touch(os.path.join(export_dir, "game", "index.html"))
            self.assertEqual(subprocess.run(["git", "check-ignore", "-q", os.path.join(export_dir, "game", "index.html")], cwd=tree).returncode, 0)
            self.assertEqual(buildguard.uncovered_outputs(tree), [])
            roots = [root.path for root in buildguard.output_roots(tree, [], crashed=True, build_dir=None, trybuild_build_dirs=[])]
            self.assertEqual([root for root in roots if util.is_under(export_dir, root)], [])

    def test_an_export_is_told_of_every_folder_a_recovery_deletes(self) -> None:
        with _fixture() as tree:
            beside = os.path.dirname(tree)
            build_dir, trybuild = os.path.join(beside, "cache", "own"), os.path.join(beside, "cache", "trybuild")
            other = os.path.join(beside, "other")
            nested = os.path.join(other, "nested")
            for directory in (other, nested):
                for name in ("project.xml", "Game.csproj", "bin/x", ".buckminster/x", "exports/x"):
                    _touch(os.path.join(directory, name))
            for directory in (build_dir, *(cargodirs.separate_build_dir(build_dir, name) for name in cargodirs.SEPARATE), trybuild):
                _touch(os.path.join(directory, "x"))
            # A project of its own that only the outer one's recovery deletes.
            for name in ("project.xml", "exports/x"):
                _touch(os.path.join(other, "bin", "inner", name))

            def told(directory: str) -> bool:
                out = os.path.join(directory, "out")
                with mock.patch.object(cargodirs, "trybuild_build_dirs", return_value=[trybuild]):
                    return any(util.is_under(out, root.path) for root in buildguard.roots_around(tree, os.path.join(tree, "demo", "game"), out, build_dir, "cargo", {}))

            # Asked first, as an export would, while everything is there.
            before = {directory: told(directory) for directory, _, _ in os.walk(beside)}
            _plant_marker(tree, "boot-before-the-crash", [other, nested])
            cargo = buildguard.CargoQueries(resolve=lambda: buildguard.BuildDir(path=build_dir, problem=None), probe=lambda: _OWN_PROBES, trybuild=lambda: [trybuild])
            with contextlib.redirect_stdout(io.StringIO()), _guard(tree, _FakePlatform(_BOOT), cargo):
                pass
            deleted = [directory for directory in before if not os.path.exists(directory)]
            for directory in (trybuild, os.path.join(other, "bin"), os.path.join(nested, ".buckminster"), os.path.join(other, "bin", "inner", "exports")):
                self.assertIn(directory, deleted)
            self.assertEqual([directory for directory in deleted if not before[directory]], [])
            self.assertEqual([directory for directory in (tree, other, os.path.join(other, "exports"), nested, beside) if before[directory]], [])

    def test_an_export_is_told_of_the_projects_outputs_that_a_link_in_it_leads_to(self) -> None:
        with _fixture() as tree:
            tests = os.path.join(os.path.dirname(tree), "tests-elsewhere")
            _touch(os.path.join(tests, "Unit", "Unit.csproj"))
            # Outside the tree, whose own projects a recovery always covers.
            project = os.path.join(os.path.dirname(tree), "other")
            _touch(os.path.join(project, "project.xml"))
            provision.link_dir(os.path.join(project, "tests"), tests)
            out = os.path.join(tests, "Unit", "bin", "out")
            with mock.patch.object(cargodirs, "trybuild_build_dirs", return_value=[]):
                self.assertTrue(any(util.is_under(out, root.path) for root in buildguard.roots_around(tree, project, out, None, "cargo", {})))


if __name__ == "__main__":
    unittest.main()


@unittest.skipUnless(sys.platform.startswith("linux"), "syncfs")
class LinuxSyncTests(unittest.TestCase):
    def test_a_path_not_yet_created_syncs_its_filesystem_and_a_relative_one_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as directory:
            buildguard.current_platform().sync([os.path.join(directory, "not", "yet", "built")])
        with self.assertRaises(RuntimeError):
            buildguard.current_platform().sync(["{cargo-cache-home}/build"])
