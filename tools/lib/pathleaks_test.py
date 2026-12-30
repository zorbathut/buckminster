"""Unit tests for the export's leak scan: what it looks for and how a path can be spelled in a file, on hand-built folders under a fixture machine whose roots exist only in the test."""

import dataclasses
import gzip
import os
import struct
import tempfile
import time
import unittest
import zlib

from lib import binaryid_test
from lib import pathleaks
from lib import util


def _path(*parts: str) -> str:
    """An absolute path on this OS, so the fixture machine's roots survive needles()'s normalization on Windows too."""
    return os.path.join(os.path.abspath(os.sep), *parts)


def _roots(username: str | None = "someone") -> pathleaks.MachineRoots:
    return pathleaks.MachineRoots(
        checkout=_path("work", "someone", "game-engine"),
        main_checkout=_path("work", "someone", "game-engine-main"),
        home=_path("home", "someone"),
        cargo_home=_path("home", "someone", ".cargo"),
        rustup_home=_path("home", "someone", ".rustup"),
        toolchain=_path("home", "someone", ".rustup", "toolchains", "1.0-x86_64"),
        build_dir=_path("cache", "someone", "cargo-build-export"),
        user_cache=_path("home", "someone", ".cache", "buckminster"),
        username=username,
    )


def _under(path: str, roots: tuple[str, ...]) -> bool:
    return any(os.path.normcase(path) == os.path.normcase(root) or os.path.normcase(path).startswith(os.path.normcase(root) + os.sep) for root in roots)


def _needles(roots: tuple[str, ...], username: str | None, case_insensitive: bool) -> pathleaks.Needles:
    return pathleaks.Needles(roots=roots, username=username, case_insensitive=case_insensitive)


def _scan(files: dict[str, bytes], needles: pathleaks.Needles, exempt: frozenset[tuple[int, str]] = frozenset()) -> list[pathleaks.Problem]:
    with tempfile.TemporaryDirectory() as temp:
        for name, data in files.items():
            path = os.path.join(temp, name)
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path, "wb") as handle:
                handle.write(data)
        return pathleaks.scan(temp, needles, exempt)


_POSIX = _needles(("/home/someone",), None, False)
_WINDOWS = _needles(("C:\\Users\\Someone",), None, True)


class Roots(unittest.TestCase):
    def test_every_link_root_lies_under_a_needle_root(self) -> None:
        roots = _roots()
        needles, _ = pathleaks.needles(roots, case_insensitive=False)
        for name, path in roots.link_roots():
            with self.subTest(root=name):
                self.assertTrue(_under(path, needles.roots), path)
        # The stages sit outside every root they link, so no link leads back into a stage.
        self.assertFalse(_under(pathleaks.link_stages_dir(), tuple(path for _, path in roots.link_roots())))

    def test_the_superusers_name_isnt_looked_for_but_its_home_is(self) -> None:
        roots = dataclasses.replace(_roots(username="root"), home=_path("root"))
        needles, notes = pathleaks.needles(roots, case_insensitive=False)
        self.assertIsNone(needles.username)
        self.assertIn(_path("root"), needles.roots)
        self.assertTrue(any("root" in note for note in notes))

    def test_every_remap_source_lies_under_a_needle_root(self) -> None:
        roots = _roots()
        needles, _ = pathleaks.needles(roots, case_insensitive=False)
        sources = [flag.removeprefix("--remap-path-prefix=").rsplit("=", 1)[0] for flag in pathleaks.remap_flags(roots, os.path.join(roots.checkout, "src", "target", "export"))]
        self.assertEqual(len(sources), 7)
        for source in sources:
            with self.subTest(source=source):
                self.assertTrue(_under(source, needles.roots), source)

    def test_the_linker_reads_the_environment_the_tool_sets(self) -> None:
        with open(os.path.join(util.repo_root(), "src", "export-link", "rust", "main.rs"), encoding="utf-8") as handle:
            source = handle.read()
        for name in (pathleaks.LINK_ROOTS_VAR, pathleaks.LINK_LLD_VAR, pathleaks.LINK_STAGES_VAR):
            self.assertIn(f'"{name}"', source)
        self.assertEqual(set(pathleaks.link_env(_roots(), "x86_64-pc-windows-msvc")), {pathleaks.LINK_ROOTS_VAR, pathleaks.LINK_LLD_VAR, pathleaks.LINK_STAGES_VAR})

    def test_a_shared_home_and_a_nameless_user_are_noted_not_looked_for(self) -> None:
        filesystem_root = os.path.abspath(os.sep)
        roots = pathleaks.MachineRoots(checkout=_path("work", "x"), main_checkout=_path("work", "x"), home=tempfile.gettempdir(), cargo_home=filesystem_root, rustup_home=_path("opt", "rustup"), toolchain=_path("opt", "rustup", "tc"), build_dir=None, user_cache=_path("opt", "cache"), username=None)
        needles, notes = pathleaks.needles(roots, case_insensitive=False)
        self.assertFalse(_under(tempfile.gettempdir(), needles.roots))
        self.assertNotIn(filesystem_root, needles.roots)
        self.assertIsNone(needles.username)
        self.assertEqual(len(notes), 3)
        self.assertIn(_path("work", "x"), needles.roots)


class Spellings(unittest.TestCase):
    def test_a_root_is_found_in_utf8_and_utf16_with_every_separator(self) -> None:
        for encoding in ("utf-8", "utf-16-le"):
            for spelling in ("/home/someone/x", "\\home\\someone\\x", "\\\\home\\\\someone\\\\x"):
                with self.subTest(encoding=encoding, spelling=spelling):
                    problems = _scan({"f.bin": b"\0junk" + spelling.encode(encoding) + b"\0"}, _POSIX)
                    self.assertEqual(len(problems), 1)
                    leak = problems[0]
                    assert isinstance(leak, pathleaks.Leak)
                    self.assertEqual(leak.encoding, encoding)

    def test_a_root_is_found_at_the_end_of_a_path_but_not_in_a_longer_name(self) -> None:
        self.assertEqual(len(_scan({"f": b"cwd=/home/someone\0"}, _POSIX)), 1)
        self.assertEqual(_scan({"f": b"/home/someoneelse/x /home/someone.d"}, _POSIX), [])

    def test_windows_needles_match_whatever_the_case_and_posix_ones_dont(self) -> None:
        self.assertEqual(len(_scan({"f": "c:/USERS/someone/x".encode("utf-16-le")}, _WINDOWS)), 1)
        self.assertEqual(_scan({"f": b"/HOME/someone/x"}, _POSIX), [])

    def test_a_non_ascii_letter_matches_its_other_case_on_windows(self) -> None:
        needles = _needles(("C:\\Users\\Åsa",), None, True)
        for encoding in ("utf-8", "utf-16-le"):
            with self.subTest(encoding=encoding):
                self.assertEqual(len(_scan({"f": "C:\\users\\åSA\\x".encode(encoding)}, needles)), 1)

    def test_the_username_matches_only_as_a_whole_path_component(self) -> None:
        needles = _needles((), "someone", False)
        self.assertEqual(len(_scan({"f": b"D:\\builds\\someone\\out.obj"}, needles)), 1)
        self.assertEqual(_scan({"f": b"/srv/someones/x someone/ x/someone"}, needles), [])

    def test_a_problem_names_the_file_the_needle_and_the_encoding(self) -> None:
        (leak,) = _scan({"sub/f.pdb": "x\\home\\someone\\y".encode("utf-16-le")}, _POSIX)
        assert isinstance(leak, pathleaks.Leak)
        self.assertEqual(leak.path, "sub/f.pdb")
        self.assertEqual(leak.needle, "/home/someone")
        self.assertEqual(leak.encoding, "utf-16-le")
        self.assertIn("sub/f.pdb", str(leak))


class Files(unittest.TestCase):
    def test_a_byte_identical_prebuilt_is_exempt_and_a_changed_one_isnt(self) -> None:
        prebuilt = b"upstream built this in /home/someone/ci"
        with tempfile.TemporaryDirectory() as temp:
            path = os.path.join(temp, "lib.so")
            with open(path, "wb") as handle:
                handle.write(prebuilt)
            exempt = pathleaks.exemptions([path])
        self.assertEqual(_scan({"lib.so": prebuilt}, _POSIX, exempt), [])
        self.assertEqual(len(_scan({"lib.so": prebuilt + b"!"}, _POSIX, exempt)), 1)

    def _unpublished(self, published: bytes, shipped: bytes, needles: pathleaks.Needles = _POSIX) -> int:
        return len(pathleaks.without_published(_scan({"game/Some.dll": shipped}, needles), [published], needles))

    def test_a_published_path_is_exempt_only_whole(self) -> None:
        theirs = b"\0/home/someone/work/lib/obj/Some.Library.pdb\0"
        self.assertEqual(self._unpublished(b"MZ published" + theirs, b"rewritten" + theirs), 0)
        for case, shipped in {
            "another path beside it": theirs + b"/home/someone/game/Game.cs\0",
            "a longer path": theirs[:-1] + b".bak\0",
            "the start of it": b"/home/someone/work\0",
            "the end of another": b"\0/mnt/secret" + theirs[1:],
            "another in Latin-1": theirs[:-1] + b"\xe9\0",
            "one too long to be a path": theirs[:-1] + b"/x" * 5000,
        }.items():
            with self.subTest(case=case):
                self.assertEqual(self._unpublished(b"MZ published" + theirs, shipped), 1)

    def test_a_published_path_found_by_the_users_name_is_exempt_only_whole(self) -> None:
        needles = _needles((), "someone", False)
        published = b"\0/Users/someone/work/A.cs\0"
        self.assertEqual(self._unpublished(published, published, needles), 0)
        self.assertEqual(self._unpublished(published, b"\0/mnt/client/someone/work/A.cs\0", needles), 1)

    def test_a_published_string_literals_path_is_exempt_wherever_a_build_moves_it(self) -> None:
        # .NET's string literals follow each other in UTF-16, each with its length before it, in one byte or two, and one byte after.
        def literals(*values: str) -> bytes:
            lengths = [2 * len(value) + 1 for value in values]
            return b"".join((bytes([length]) if length < 0x80 else bytes([0x80 | length >> 8, length & 0xFF])) + value.encode("utf-16-le") + b"\0" for length, value in zip(lengths, values))

        for path in ["/home/someone/work/lib/A.cs", "/home/someone/work/" + "long/" * 20 + "A.cs"]:
            published = literals("before", path, "after it")
            for shipped in [literals(path, "x"), literals("other", "words", path), literals("odd" * 30, path, "even" * 40)]:
                with self.subTest(path=path, shipped=shipped):
                    self.assertEqual(self._unpublished(published, shipped), 0)
            self.assertEqual(self._unpublished(published, literals("before", "/home/someone/game/A.cs", "after it")), 1)

    def test_paths_in_an_embedded_pdb_are_exempt_only_whole_too(self) -> None:
        def assembly(directory: bytes, text: str) -> bytes:
            pdb = binaryid_test.portable_pdb_fixture([(b"/", [b"", b"home", b"someone", directory, b"A.cs"])], False) + b"\0\0" + text.encode("utf-16-le") + b"\0\0"
            deflate = zlib.compressobj(wbits=-15)
            record = b"MPDB" + struct.pack("<I", len(pdb)) + deflate.compress(pdb) + deflate.flush()
            return binaryid_test.pe_fixture(record, binaryid_test.EMBEDDED_PORTABLE_PDB, None)

        published = assembly(b"lib", "/home/someone/lib/B.cs")
        self.assertEqual(self._unpublished(published, published), 0)
        self.assertEqual(self._unpublished(published, assembly(b"game", "/home/someone/game/B.cs")), 2)

    def test_a_long_line_of_paths_doesnt_hold_up_the_scan(self) -> None:
        line = b"/home/someone/a;" * 20000
        started = time.monotonic()
        self.assertEqual(self._unpublished(b"/home/someone/b", line), 20000)
        self.assertLess(time.monotonic() - started, 20)

    def test_compressed_siblings_follow_their_plain_file_and_lone_ones_are_read_or_refused(self) -> None:
        leaky = b"/home/someone/x"
        self.assertEqual(_scan({"a.js": b"clean", "a.js.br": leaky, "a.js.gz": leaky}, _POSIX), [])
        (lone_gz,) = _scan({"b.dat.gz": gzip.compress(leaky)}, _POSIX)
        self.assertIsInstance(lone_gz, pathleaks.Leak)
        (lone_br,) = _scan({"c.dat.br": b"anything"}, _POSIX)
        self.assertIsInstance(lone_br, pathleaks.Unscannable)

    def test_a_path_split_across_a_portable_pdbs_document_name_parts_is_found(self) -> None:
        pdb = binaryid_test.portable_pdb_fixture([(b"/", [b"", b"home", b"someone", b"Game.cs"])], False)
        self.assertNotIn(b"/home/someone", pdb)
        (leak,) = _scan({"Game.pdb": pdb}, _POSIX)
        assert isinstance(leak, pathleaks.Leak)
        self.assertEqual(leak.encoding, "portable PDB document name")

    def test_a_path_in_an_embedded_portable_pdbs_document_names_is_found(self) -> None:
        pdb = binaryid_test.portable_pdb_fixture([(b"/", [b"", b"home", b"someone", b"Game.cs"])], False)
        deflate = zlib.compressobj(wbits=-15)
        record = b"MPDB" + struct.pack("<I", len(pdb)) + deflate.compress(pdb) + deflate.flush()
        (leak,) = _scan({"Game.dll": binaryid_test.pe_fixture(record, binaryid_test.EMBEDDED_PORTABLE_PDB, None)}, _POSIX)
        assert isinstance(leak, pathleaks.Leak)
        self.assertEqual(leak.encoding, "embedded portable PDB document name")

    def test_a_broken_portable_pdb_is_refused(self) -> None:
        pdb = binaryid_test.portable_pdb_fixture([(b"/", [b"a", b"b"])], False)
        (problem,) = _scan({"Game.pdb": pdb[:len(pdb) - 8]}, _POSIX)
        self.assertIsInstance(problem, pathleaks.Unscannable)

    def test_describe_lists_a_few_hits_per_file_and_counts_the_rest(self) -> None:
        problems = _scan({"many": b" /home/someone/x" * 9, "one": b"/home/someone"}, _POSIX)
        lines = pathleaks.describe(problems)
        self.assertEqual(len(lines), 5 + 1 + 1)
        self.assertTrue(lines[5].startswith("many:"))


if __name__ == "__main__":
    unittest.main()
