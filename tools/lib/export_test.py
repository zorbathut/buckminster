"""Unit tests for the export's decisions: the target vocabulary, the output folder's lifecycle, the path remap, the lanes, and the record."""

import contextlib
import io
import json
import os
import subprocess
import tempfile
import unittest

from lib import export
from lib import matrix
from lib import pathleaks
from lib import placeholders
from lib import platforms
from lib import provision
from lib import util
from lib import webvariant
from lib.arch import Arch

_LINUX = matrix.Host(matrix.Platform.LINUX, Arch.X64)
_WINDOWS = matrix.Host(matrix.Platform.WINDOWS, Arch.X64)


class Targets(unittest.TestCase):
    def test_the_targets_derive_from_the_release_variants_and_the_platforms(self) -> None:
        names = [target.name for target in export.all_targets()]
        expected = ["web-" + variant.name for variant in webvariant.ALL if variant.release] + [platform.name for platform in platforms.PLATFORMS]
        self.assertEqual(names, expected)
        self.assertIn("web-release-aot", names)
        self.assertIn("windows-x64", names)

    def test_each_target_parses_on_the_host_that_builds_it(self) -> None:
        for target in export.all_targets():
            host = target.platform.host if isinstance(target, export.DesktopTarget) else _LINUX
            with self.subTest(target=target.name):
                self.assertEqual(export.parse_target(target.name, host), target)

    def test_web_targets_parse_on_every_host(self) -> None:
        for host in matrix.HOSTS:
            with self.subTest(host=host):
                self.assertIsInstance(export.parse_target("web-release", host), export.WebTarget)

    def test_unknown_unbuildable_and_dev_targets_are_refused_differently(self) -> None:
        with self.assertRaises(export.ExportError) as unknown:
            export.parse_target("playstation", _LINUX)
        with self.assertRaises(export.ExportError) as unbuildable:
            export.parse_target("windows-x64", _LINUX)
        with self.assertRaises(export.ExportError) as dev:
            export.parse_target("web-debug", _LINUX)
        messages = [str(unknown.exception), str(unbuildable.exception), str(dev.exception)]
        self.assertEqual(len(set(messages)), 3)
        # The unknown one lists what exists; the unbuildable one names where it builds.
        self.assertIn("linux-x64", messages[0])
        self.assertIn(_WINDOWS.name, messages[1])

    def test_the_listing_marks_what_each_host_cannot_build_and_parsing_refuses_it_for_that_reason(self) -> None:
        desktop = {platform.name for platform in platforms.PLATFORMS}
        for host in matrix.HOSTS:
            entries = {entry.name: entry for entry in export.target_entries(host)}
            self.assertEqual(list(entries), [target.name for target in export.all_targets()])
            foreign = {name for name, entry in entries.items() if entry.unavailable is not None}
            # A host's own target is named as it is; one that exports nothing (macOS) has none.
            self.assertEqual(foreign, desktop - {host.name}, host)
            for name in foreign:
                with self.subTest(host=host.name, target=name), self.assertRaises(export.ExportError) as refused:
                    export.parse_target(name, host)
                self.assertIn(entries[name].unavailable or "", str(refused.exception))

    def test_the_development_names_are_the_web_variants_no_target_takes(self) -> None:
        names = {target.name for target in export.all_targets()}
        self.assertIn("web-debug", export.development_target_names())
        self.assertFalse(names & set(export.development_target_names()))

    def test_an_export_lane_differs_from_every_dev_lane_and_by_whether_it_strips_names(self) -> None:
        kinds = {export.lane_kind(target, symbols) for target in export.all_targets() for symbols in export.SYMBOLS}
        self.assertFalse(kinds & {variant.name for variant in webvariant.ALL})
        web = export.parse_target("web-release-aot", _LINUX)
        self.assertNotEqual(export.lane_kind(web, export.SYMBOLS_KEEP), export.lane_kind(web, export.SYMBOLS_SHIP))
        desktop = export.parse_target("linux-x64", _LINUX)
        # Desktop symbols are moved after the build, so both modes share one build.
        self.assertEqual(export.lane_kind(desktop, export.SYMBOLS_KEEP), export.lane_kind(desktop, export.SYMBOLS_SHIP))


class OutDir(unittest.TestCase):
    def test_an_existing_out_dir_is_refused_and_left_alone(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            out = os.path.join(temp, "out")
            os.mkdir(out)
            with open(os.path.join(out, "mine.txt"), "w") as handle:
                handle.write("x")
            with self.assertRaises(export.ExportError):
                export.begin(out, [])
            self.assertEqual(os.listdir(out), ["mine.txt"])
            self.assertFalse(os.path.exists(out + ".partial"))

    def test_the_export_is_written_to_partial_and_renamed_into_place(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            out = os.path.join(temp, "out")
            partial = export.begin(out, [])
            self.assertEqual(partial, out + ".partial")
            self.assertFalse(os.path.exists(out))
            self.assertEqual(export.finish(partial), out)
            self.assertTrue(os.path.isdir(out))
            self.assertFalse(os.path.exists(partial))

    def test_a_torn_partial_stays_a_partial(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            out = os.path.join(temp, "out")
            export.begin(out, [])
            # The export died here: the next one refuses rather than finishing or deleting it.
            with self.assertRaises(export.ExportError):
                export.begin(out, [])
            self.assertTrue(os.path.isdir(out + ".partial"))
            self.assertFalse(os.path.exists(out))

    def test_an_out_dir_where_crash_recovery_deletes_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            guarded = os.path.join(temp, "src", "target")
            os.makedirs(guarded)
            for out in (guarded, os.path.join(guarded, "export")):
                with self.subTest(out=out), self.assertRaises(export.ExportError):
                    export.check_out_dir(out, [guarded])
            # A sibling whose name merely starts the same isn't inside it.
            export.check_out_dir(guarded + "-exports", [guarded])

    def test_links_are_followed_to_tell_whether_an_out_dir_is_in_a_guarded_folder(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            guarded = os.path.join(temp, "target")
            inside = os.path.join(guarded, "exports")
            os.makedirs(inside)
            link = os.path.join(temp, "link")
            provision.link_dir(link, inside)
            with self.assertRaises(export.ExportError):
                export.check_out_dir(os.path.join(link, "game"), [guarded])
            # A guarded folder named through a link is the same folder.
            named = os.path.join(temp, "named")
            provision.link_dir(named, temp)
            with self.assertRaises(export.ExportError):
                export.check_out_dir(os.path.join(guarded, "game"), [os.path.join(named, "target")])
            # A link that leads out of one is deleted without what it leads to.
            outside = os.path.join(temp, "outside")
            os.makedirs(outside)
            out = os.path.join(guarded, "out")
            provision.link_dir(out, outside)
            export.check_out_dir(os.path.join(out, "game"), [guarded])

    def test_a_failure_removes_the_partial_and_a_kill_leaves_it(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            out = os.path.join(temp, "out")
            with self.assertRaises(RuntimeError):
                with export.working_folder(out, []) as partial:
                    open(os.path.join(partial, "half"), "w").close()
                    raise RuntimeError("a refused check")
            self.assertFalse(os.path.exists(out + ".partial"))
            with self.assertRaises(util.Terminated):
                with export.working_folder(out, []):
                    raise util.Terminated(137)
            self.assertTrue(os.path.isdir(out + ".partial"))
            self.assertFalse(os.path.exists(out))

    def test_an_out_dir_in_a_missing_folder_is_refused(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            with self.assertRaises(export.ExportError):
                export.check_out_dir(os.path.join(temp, "missing", "out"), [])


def _touch(path: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    open(path, "wb").close()


class Placeholders(unittest.TestCase):
    def _check(self, tracked: bool, allowed: bool) -> str:
        """What checking a project prints, in an engine checkout whose own source holds a draft."""
        with tempfile.TemporaryDirectory() as engine:
            subprocess.run(["git", "init", "-q"], cwd=engine, check=True)
            project = os.path.join(engine, "test-project")
            os.mkdir(project)
            for path, text in ((os.path.join(engine, "engine.js"), f"[{placeholders.TOKEN}: test draft]"), (os.path.join(project, "project.xml"), "<project/>")):
                with open(path, "w", encoding="utf-8") as handle:
                    handle.write(text)
            if tracked:
                subprocess.run(["git", "add", "-A"], cwd=engine, check=True)
            output = io.StringIO()
            with contextlib.redirect_stdout(output):
                export.check_placeholders(engine, project, allowed)
            return output.getvalue()

    def test_a_project_of_ours_is_refused_with_the_list(self) -> None:
        with self.assertRaises(export.ExportError) as refused:
            self._check(tracked=True, allowed=False)
        self.assertIn("engine.js:1: ", str(refused.exception))

    def test_allowed_it_exports_and_still_lists(self) -> None:
        self.assertIn("engine.js:1: ", self._check(tracked=True, allowed=True))

    def test_anyone_elses_project_exports_in_silence(self) -> None:
        self.assertEqual(self._check(tracked=False, allowed=False), "")


class DebugFiles(unittest.TestCase):
    def test_the_native_pdb_beside_its_library_isnt_read_as_an_assemblys(self) -> None:
        windows = next(platform for platform in platforms.PLATFORMS if platform.debug_split == platforms.DebugSplit.PDB)
        native_pdb = os.path.splitext(windows.library)[0] + ".pdb"
        with tempfile.TemporaryDirectory() as temp:
            game = os.path.join(temp, "game")
            native_dir = os.path.join(temp, "native")
            for path in (os.path.join(game, windows.library), os.path.join(game, "TestGame.dll"), os.path.join(game, "TestGame.pdb"), os.path.join(native_dir, native_pdb)):
                _touch(path)
            debug, pdbs = export.desktop_debug_files(game, windows, native_dir, "")
            self.assertEqual(debug, native_pdb)
            self.assertTrue(os.path.isfile(os.path.join(game, native_pdb)))
            self.assertEqual(pdbs, ["TestGame.pdb"])


_NEEDLES = pathleaks.Needles(roots=("/home/someone",), username=None, case_insensitive=False)


class ShippedAssemblies(unittest.TestCase):
    def test_desktop_names_the_dlls_beside_the_executable(self) -> None:
        with tempfile.TemporaryDirectory() as game:
            for name in ["Test.Core.dll", "TestGame.dll", "TestGame", "libbuckminster.so"]:
                _touch(os.path.join(game, name))
            self.assertEqual(export.shipped_assemblies(game, export.parse_target("linux-x64", _LINUX)), {"Test.Core", "TestGame"})

    def test_web_names_the_frameworks_modules_with_their_fingerprints(self) -> None:
        with tempfile.TemporaryDirectory() as game:
            for name in ["Test.Core.3shg664ghc.wasm", "Test.Core.3shg664ghc.wasm.br", "Test.Core.3shg664ghc.wasm.gz", "dotnet.js"]:
                _touch(os.path.join(game, "_framework", name))
            self.assertEqual(export.shipped_assemblies(game, export.parse_target("web-release", _LINUX)), {"Test.Core.3shg664ghc"})


class Leaks(unittest.TestCase):
    @staticmethod
    def _fill(partial: str, leaking: str) -> None:
        for path in ("game/libbuckminster.so", "game/libbuckminster.so.debug", "game/TestGame.dll", "symbols/export.json"):
            _touch(os.path.join(partial, path))
        with open(os.path.join(partial, leaking), "wb") as handle:
            handle.write(b"built in /home/someone/engine")

    def test_a_leak_in_the_engines_native_files_is_an_engine_bug_and_elsewhere_a_user_error(self) -> None:
        native = export.Binary(path="libbuckminster.so", identity={"elf_build_id": "ab"}, debug_files=("libbuckminster.so.debug",), engine=True)
        managed = export.Binary(path="TestGame.dll", identity={"mvid": "x"}, debug_files=("TestGame.pdb",), engine=False)
        engine_files = export.engine_built([native, managed])
        self.assertEqual(engine_files, {"game/libbuckminster.so", "game/libbuckminster.so.debug", "symbols/libbuckminster.so.debug"})
        for leaking, error in (("game/libbuckminster.so.debug", RuntimeError), ("game/TestGame.dll", export.ExportError)):
            with self.subTest(leaking=leaking), tempfile.TemporaryDirectory() as temp:
                out = os.path.join(temp, "out")
                with self.assertRaises(error) as raised:
                    with export.working_folder(out, []) as partial:
                        self._fill(partial, leaking)
                        export.check_leaks(partial, _NEEDLES, frozenset(), engine_files)
                self.assertIs(type(raised.exception), error)
                self.assertIn(leaking, str(raised.exception))
                self.assertFalse(os.path.exists(out + ".partial"))

    def test_a_clean_export_passes(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            partial = export.begin(os.path.join(temp, "out"), [])
            _touch(os.path.join(partial, "game", "TestGame.dll"))
            export.check_leaks(partial, _NEEDLES, frozenset(), set())


def _binary(path: str) -> export.Binary:
    return export.Binary(path=path, identity={"sha256": "ab" * 32}, debug_files=(path + ".names",), engine=True)


class Record(unittest.TestCase):
    def test_the_record_is_versioned_sorted_and_stable(self) -> None:
        target = export.parse_target("web-release", _LINUX)
        first = export.record(target, export.SYMBOLS_KEEP, "abc.dirty", None, [_binary("b.wasm"), _binary("a.wasm")])
        second = export.record(target, export.SYMBOLS_KEEP, "abc.dirty", None, [_binary("a.wasm"), _binary("b.wasm")])
        self.assertEqual(first, second)
        content = json.loads(first)
        self.assertEqual(content["format"], export.RECORD_FORMAT)
        self.assertEqual(content["target"], "web-release")
        self.assertEqual(content["engine_revision"], "abc.dirty")
        self.assertIsNone(content["project_revision"])
        self.assertEqual([binary["path"] for binary in content["binaries"]], ["a.wasm", "b.wasm"])
        self.assertEqual(list(content), sorted(content))


class Stamp(unittest.TestCase):
    def test_a_folder_outside_any_repository_has_no_revision(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            self.assertIsNone(export.revision(temp))

    def test_a_missing_git_is_a_clean_error(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            path = os.environ.get("PATH", "")
            os.environ["PATH"] = temp
            try:
                with self.assertRaises(export.ExportError):
                    export.revision(temp)
            finally:
                os.environ["PATH"] = path

    def test_each_repository_stamps_its_own_assemblies(self) -> None:
        self.assertEqual(export.stamp_properties("e1", None), ["-p:BuckminsterEngineRevision=e1", "-p:BuckminsterProjectRevision="])


if __name__ == "__main__":
    unittest.main()
