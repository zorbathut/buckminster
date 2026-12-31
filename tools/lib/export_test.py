"""Unit tests for the export's decisions: the target vocabulary, the output folder's lifecycle, the path remap, the lanes, and the record."""

import contextlib
import io
import json
import os
import re
import subprocess
import tempfile
import unittest
import unittest.mock
import zipfile
from collections.abc import Generator

from lib import androidexport
from lib import androidsigning
from lib import appinfo_test
from lib import elf_test
from lib import export
from lib import matrix
from lib import pathleaks
from lib import placeholders
from lib import platforms
from lib import projectgen
from lib import provision
from lib import toolchains
from lib import util
from lib import webvariant
from lib.arch import Arch

_LINUX = matrix.Host(matrix.Platform.LINUX, Arch.X64)
_WINDOWS = matrix.Host(matrix.Platform.WINDOWS, Arch.X64)


class Targets(unittest.TestCase):
    def test_the_targets_derive_from_the_release_variants_and_the_platforms(self) -> None:
        names = [target.name for target in export.all_targets()]
        expected = ["web-" + variant.name for variant in webvariant.ALL if variant.release] + [platform.name for platform in platforms.PLATFORMS] + ["android-bundle", "android-apk"]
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
            self.assertEqual(foreign, (desktop - {host.name}) | (set[str]() if host == _LINUX else {"android-bundle", "android-apk"}), host)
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


class UnsafeThreads(unittest.TestCase):
    """The threaded web build is refused, and only that one, unless asked for by name."""

    @staticmethod
    def _check(target: export.Target, allowed: bool) -> str:
        with contextlib.redirect_stdout(io.StringIO()) as output:
            export.check_threads(target, allowed)
        return output.getvalue()

    def test_exactly_the_threaded_web_exports_are_refused(self) -> None:
        refused: list[export.Target] = []
        for target in export.all_targets():
            try:
                self.assertEqual(self._check(target, allowed=False), "")
            except export.ExportError:
                refused.append(target)
        self.assertEqual([target.name for target in refused], ["web-release-aot-threads"])

    def test_allowed_it_passes_and_warns(self) -> None:
        threaded = export.WebTarget(webvariant.WebVariant(release=True, aot=True, threads=True))
        self.assertNotEqual(self._check(threaded, allowed=True), "")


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
            self.assertEqual(export.parse_target("linux-x64", _LINUX).shipped_assemblies(game), {"Test.Core", "TestGame"})

    def test_web_names_the_frameworks_modules_with_their_fingerprints(self) -> None:
        with tempfile.TemporaryDirectory() as game:
            for name in ["Test.Core.3shg664ghc.wasm", "Test.Core.3shg664ghc.wasm.br", "Test.Core.3shg664ghc.wasm.gz", "dotnet.js"]:
                _touch(os.path.join(game, "_framework", name))
            self.assertEqual(export.parse_target("web-release", _LINUX).shipped_assemblies(game), {"Test.Core.3shg664ghc"})


_APP = "<app><id>com.mystudio.mygame</id><version>1.2</version><build>7</build><icon><foreground>front.png</foreground><background>back.png</background></icon></app>"
_KEY = androidsigning.Key("/keys/k.jks", "upload", "secret", "ab" * 32)


class Android(unittest.TestCase):
    @contextlib.contextmanager
    def _project(self, app: str) -> Generator[str]:
        with tempfile.TemporaryDirectory() as project:
            with open(os.path.join(project, projectgen.PROJECT_FILE), "w", encoding="utf-8") as handle:
                handle.write(f'<project format="2"><name>My Game</name><packages><li>stage</li></packages>{app}</project>')
            for name in ("front.png", "back.png"):
                with open(os.path.join(project, name), "wb") as image:
                    image.write(appinfo_test.png(512, 512))
            yield project

    def test_a_project_that_lacks_fields_is_told_all_of_them(self) -> None:
        target = export.parse_target("android-apk", _LINUX)
        for app, missing in (("", ["<id>", "<version>", "<build>", "<icon>"]), ("<app><id>a.b</id><build>1</build></app>", ["<version>", "<icon>"])):
            with self.subTest(app=app), self._project(app) as project:
                with self.assertRaises(export.ExportError) as raised:
                    export.check_project(project, target, export.SYMBOLS_KEEP)
                self.assertEqual([field for field in ("<id>", "<version>", "<build>", "<icon>") if field in str(raised.exception)], missing)
                # Every other target runs without them.
                export.check_project(project, export.parse_target("web-release", _LINUX), export.SYMBOLS_KEEP)
        with self._project(_APP) as project:
            export.check_project(project, target, export.SYMBOLS_KEEP)

    def test_an_icon_that_isnt_there_is_refused_with_them(self) -> None:
        with self._project(_APP.replace("front.png", "nowhere.png")) as project, self.assertRaises(projectgen.ProjectError):
            export.check_project(project, export.parse_target("android-apk", _LINUX), export.SYMBOLS_KEEP)

    def test_the_command_takes_a_key_for_android_alone_and_needs_all_of_it(self) -> None:
        asked = util.load_command("export").key_asked_for
        apk, web = export.parse_target("android-apk", _LINUX), export.parse_target("web-release", _LINUX)
        games, elsewhere = os.path.abspath("games"), os.path.abspath("k.jks")
        self.assertEqual(asked(apk, os.path.join("keys", "k.jks"), "upload", games), androidsigning.Request(os.path.join(games, "keys", "k.jks"), "upload"))
        self.assertEqual(asked(apk, elsewhere, "upload", games), androidsigning.Request(elsewhere, "upload"))
        self.assertIsNone(asked(web, None, None, games))
        for target, keystore, alias in ((apk, None, None), (apk, "k.jks", None), (apk, None, "upload"), (web, "k.jks", None), (web, None, "upload")):
            with self.subTest(target=target.name, keystore=keystore, alias=alias), self.assertRaises(export.ExportError):
                asked(target, keystore, alias, games)

    def test_debug_files_in_the_package_are_refused(self) -> None:
        with self._project(_APP) as project:
            with self.assertRaises(export.ExportError):
                export.check_project(project, export.parse_target("android-bundle", _LINUX), export.SYMBOLS_SHIP)

    def test_only_an_apk_must_have_the_pinned_key(self) -> None:
        apk, bundle = export.AndroidTarget(androidexport.Format.APK), export.AndroidTarget(androidexport.Format.BUNDLE)
        with self._project(_APP) as project:
            export.check_certificate(projectgen.plan(project, util.repo_root()), apk, _KEY)
        with self._project(_APP.replace("</app>", f"<certificate>{'AB' * 32}</certificate></app>")) as project:
            export.check_certificate(projectgen.plan(project, util.repo_root()), apk, _KEY)
        with self._project(_APP.replace("</app>", f"<certificate>{'cd' * 32}</certificate></app>")) as project:
            layout = projectgen.plan(project, util.repo_root())
            export.check_certificate(layout, bundle, _KEY)
            with self.assertRaises(export.ExportError) as raised:
                export.check_certificate(layout, apk, _KEY)
            self.assertIn("cd" * 32, str(raised.exception))
            self.assertIn("ab" * 32, str(raised.exception))
            self.assertNotIn(_KEY.password, str(raised.exception))


class StorageId(unittest.TestCase):
    _ID = "com.mystudio.mygame"

    def _check(self, app_id: str | None, *files: bytes) -> None:
        with tempfile.TemporaryDirectory() as directory:
            project = os.path.join(directory, "game")
            os.mkdir(project)
            with open(os.path.join(project, "project.xml"), "w", encoding="utf-8") as handle:
                handle.write(f'<project format="2"><name>Game</name><packages><li>stage</li></packages>{"" if app_id is None else f"<app><id>{app_id}</id></app>"}</project>')
            built = os.path.join(directory, "built", "inner")
            os.makedirs(built)
            for index, data in enumerate(files):
                with open(os.path.join(built, str(index)), "wb") as handle:
                    handle.write(data)
            export.check_storage_id(os.path.dirname(built), projectgen.plan(project, util.repo_root()))

    def test_the_games_own_id_passes_however_the_runtime_has_it(self) -> None:
        for data in (b'"Buckminster.StorageId": "com.mystudio.mygame"', b"Buckminster.ProjectName\0Buckminster.StorageId\0Game\0com.mystudio.mygame\0"):
            with self.subTest(data=data):
                self._check(self._ID, b"something else", data)

    def test_any_other_is_refused(self) -> None:
        for files in ((b'"Buckminster.StorageId": "com.mystudio.mygame-dev"',), (b'"Buckminster.StorageId": "com.mystudio.mygame"', b'"Buckminster.StorageId": "com.mystudio.mygame-dev"'), (b'"Buckminster.StorageId": "com.mystudio.mygame2"',), (b"com.mystudio.mygame", b"Buckminster.StorageId"), ()):
            with self.subTest(files=files), self.assertRaises(RuntimeError):
                self._check(self._ID, *files)

    def test_a_game_without_an_id_has_nothing_to_check(self) -> None:
        self._check(None)


class SystemNeeds(unittest.TestCase):
    _LINUX_X64 = export.DesktopTarget(next(platform for platform in platforms.PLATFORMS if platform.name == "linux-x64"))
    _WINDOWS_X64 = export.DesktopTarget(next(platform for platform in platforms.PLATFORMS if platform.name == "windows-x64"))
    _OLD, _NEW = "GLIBC_2.17", "GLIBC_2.99"

    def _game(self, newer: str) -> str:
        """A Linux export's game/, whose file `newer` alone needs a glibc past the minimum: the engine's files, the runtime's, and two libraries of the game's, a package's and its own."""
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        for file in ("libbuckminster.so", "libwgpu_native.so", "TestGame", "libcoreclr.so", "libpackage.so", "content/libtest.so"):
            path = os.path.join(directory.name, *file.split("/"))
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path, "wb") as handle:
                handle.write(elf_test.library(["libc.so.6"], {"libc.so.6": [self._OLD, self._NEW] if file == newer else [self._OLD]}))
        runtime, package = "runtimepack.Test.Runtime/1.0", "Test.Package/1.0"
        described: dict[str, object] = {"targets": {"test": {runtime: {"native": {"libcoreclr.so": {}}}, package: {"native": {"libpackage.so": {}}}}}, "libraries": {runtime: {"type": "runtimepack"}, package: {"type": "package"}}}
        with open(os.path.join(directory.name, "TestGame.deps.json"), "w", encoding="utf-8") as handle:
            json.dump(described, handle)
        # Cut short, as a debug file's dynamic section is, and no program at all.
        for file, data in (("libbuckminster.so.debug", b"\x7fELF\x02\x01"), ("TestGame.dll", b"MZ")):
            with open(os.path.join(directory.name, file), "wb") as handle:
                handle.write(data)
        return directory.name

    def test_an_export_within_the_minimum_passes_without_a_word(self) -> None:
        game = self._game("")
        export.check_system_needs(game, "TestGame", self._LINUX_X64.platform)
        self.assertEqual(export.system_notes(game, self._LINUX_X64), [])

    def test_what_every_game_ships_is_refused_past_it(self) -> None:
        for file in ("libbuckminster.so", "libwgpu_native.so", "TestGame", "libcoreclr.so"):
            with self.subTest(file=file), unittest.mock.patch.dict(os.environ), self.assertRaisesRegex(RuntimeError, f"{re.escape(file)}.*{re.escape(self._NEW)}"):
                os.environ.pop(toolchains.WGPU_NATIVE_OVERRIDE, None)
                export.check_system_needs(self._game(file), "TestGame", self._LINUX_X64.platform)

    def test_a_wgpu_native_of_the_users_own_is_the_users_to_fix(self) -> None:
        with unittest.mock.patch.dict(os.environ, {toolchains.WGPU_NATIVE_OVERRIDE: "/test"}), self.assertRaises(export.ExportError):
            export.check_system_needs(self._game("libwgpu_native.so"), "TestGame", self._LINUX_X64.platform)

    def test_what_the_game_brings_is_told_of_and_let_through(self) -> None:
        for file in ("libpackage.so", "content/libtest.so"):
            with self.subTest(file=file):
                game = self._game(file)
                export.check_system_needs(game, "TestGame", self._LINUX_X64.platform)
                (note,) = export.system_notes(game, self._LINUX_X64)
                self.assertIn(file, note)
                self.assertIn(self._NEW, note)

    def test_a_library_of_the_games_that_cant_be_read_is_told_of_as_that(self) -> None:
        game = self._game("")
        # A 32-bit one.
        with open(os.path.join(game, "libold.so"), "wb") as handle:
            handle.write(b"\x7fELF\x01\x01")
        export.check_system_needs(game, "TestGame", self._LINUX_X64.platform)
        (note,) = export.system_notes(game, self._LINUX_X64)
        self.assertIn("libold.so", note)
        self.assertNotIn("newer glibc", note)

    def test_a_library_of_this_machines_that_the_engine_linked_is_refused(self) -> None:
        game = self._game("")
        with open(os.path.join(game, "libbuckminster.so"), "wb") as handle:
            handle.write(elf_test.library(["libc.so.6", "libtest-system.so.1"], {"libc.so.6": [self._OLD]}))
        with self.assertRaisesRegex(RuntimeError, r"libtest-system\.so\.1"):
            export.check_system_needs(game, "TestGame", self._LINUX_X64.platform)

    def test_no_other_system_has_a_glibc(self) -> None:
        game = self._game("libbuckminster.so")
        export.check_system_needs(game, "TestGame", self._WINDOWS_X64.platform)
        self.assertEqual(export.system_notes(game, self._WINDOWS_X64), [])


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
                        export.check_leaks(partial, _NEEDLES, frozenset(), self._restore(temp, "https://api.nuget.org/v3/index.json"), engine_files)
                self.assertIs(type(raised.exception), error)
                self.assertIn(leaking, str(raised.exception))
                self.assertFalse(os.path.exists(out + ".partial"))

    def test_a_clean_export_passes(self) -> None:
        with tempfile.TemporaryDirectory() as temp:
            partial = export.begin(os.path.join(temp, "out"), [])
            _touch(os.path.join(partial, "game", "TestGame.dll"))
            export.check_leaks(partial, _NEEDLES, frozenset(), self._restore(temp, "https://api.nuget.org/v3/index.json"), set())

    # A path that Some.Package's library carries from where it was built, a machine whose home is this one's.
    _THEIRS = b"\0/home/someone/work/package/obj/Some.pdb\0"

    def _restore(self, temp: str, source: str | None) -> str:
        """The record of a restore of Some.Package, which NuGet got from `source`."""
        directory = os.path.join(temp, "cache", "some.package", "1.0.0")
        _touch(os.path.join(directory, "some.package.nuspec"))
        with zipfile.ZipFile(os.path.join(directory, "some.package.1.0.0.nupkg"), "w", zipfile.ZIP_DEFLATED) as package:
            package.writestr("lib/Some.dll", b"as published" + self._THEIRS)
        # The unpacked copy, which someone has put a build of their own over.
        os.makedirs(os.path.join(directory, "lib"))
        with open(os.path.join(directory, "lib", "Some.dll"), "wb") as handle:
            handle.write(b"/home/someone/my/Some.pdb\0")
        if source is not None:
            with open(os.path.join(directory, ".nupkg.metadata"), "w", encoding="utf-8") as handle:
                json.dump({"version": 2, "source": source}, handle)
        extensions = os.path.join(temp, "obj")
        os.makedirs(extensions)
        with open(os.path.join(extensions, "project.assets.json"), "w", encoding="utf-8") as handle:
            json.dump({"packageFolders": {os.path.join(temp, "cache"): {}}, "targets": {"net11.0": {"Some.Package/1.0.0": {"type": "package", "runtime": {"lib/Some.dll": {}}}}}}, handle)
        return extensions

    def _check(self, source: str | None, shipped: bytes) -> None:
        with tempfile.TemporaryDirectory() as temp:
            extensions = self._restore(temp, source)
            os.makedirs(os.path.join(temp, "out", "game"))
            with open(os.path.join(temp, "out", "game", "Some.dll"), "wb") as handle:
                handle.write(shipped)
            export.check_leaks(os.path.join(temp, "out"), _NEEDLES, frozenset(), extensions, set())

    def test_a_path_a_package_from_nuget_org_brought_isnt_a_leak_though_the_build_rewrote_its_file(self) -> None:
        for source in ["https://api.nuget.org/v3/index.json", "https://www.nuget.org/api/v2/"]:
            self._check(source, b"rewritten" + self._THEIRS)
        with self.assertRaises(export.ExportError):
            self._check("https://api.nuget.org/v3/index.json", b"rewritten" + self._THEIRS + b"/home/someone/game/Some.cs\0")

    def test_a_library_changed_in_the_package_cache_is_still_searched(self) -> None:
        with self.assertRaises(export.ExportError):
            self._check("https://api.nuget.org/v3/index.json", b"/home/someone/my/Some.pdb\0")

    def test_a_package_from_anywhere_else_may_have_been_built_here(self) -> None:
        for source in ["/home/someone/packages", "https://packages.example.com/index.json", "https://api.nuget.org.example.com/", None]:
            with self.subTest(source=source), self.assertRaises(export.ExportError):
                self._check(source, b"as published" + self._THEIRS)


def _binary(path: str) -> export.Binary:
    return export.Binary(path=path, identity={"sha256": "ab" * 32}, debug_files=(path + ".names",), engine=True)


class Record(unittest.TestCase):
    def test_the_record_is_versioned_sorted_and_stable(self) -> None:
        target = export.parse_target("web-release", _LINUX)
        first = export.record(target, export.SYMBOLS_KEEP, "abc.dirty", None, [_binary("b.wasm"), _binary("a.wasm")], None)
        second = export.record(target, export.SYMBOLS_KEEP, "abc.dirty", None, [_binary("a.wasm"), _binary("b.wasm")], None)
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
