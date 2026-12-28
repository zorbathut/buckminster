"""Unit tests for the placeholder-copy scan, over throwaway checkouts."""

import contextlib
import os
import subprocess
import tempfile
import unittest
from collections.abc import Generator

from lib import placeholders

# Built from the scan's own token, so this file holds no marker for the scan to find.
_DRAFT = f"[{placeholders.TOKEN}: test draft]"


def _write(root: str, relative: str, content: bytes) -> None:
    path = os.path.join(root, *relative.split("/"))
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as handle:
        handle.write(content)


@contextlib.contextmanager
def _checkout(tracked: dict[str, str]) -> Generator[str]:
    """An engine checkout holding `tracked`, all of it added to git."""
    with tempfile.TemporaryDirectory() as temp:
        root = os.path.join(temp, "engine")
        os.mkdir(root)
        subprocess.run(["git", "init", "-q"], cwd=root, check=True)
        for relative, text in tracked.items():
            _write(root, relative, text.encode())
        # The files' line endings as written, whatever this machine's git would convert.
        subprocess.run(["git", "-c", "core.autocrlf=false", "add", "-A"], cwd=root, check=True)
        yield root


def _places(found: list[placeholders.Placeholder]) -> list[tuple[str, int]]:
    return [(placeholder.path, placeholder.line) for placeholder in found]


_PROJECTS = {"src/engine.js": f"code\n'{_DRAFT}'\n", "demo/one/project.xml": "<project/>", "demo/one/one.cs": _DRAFT, "demo/two/project.xml": "<project/>", "demo/two/two.cs": _DRAFT}
_ENGINE = ("src/engine.js", 2)


class Finding(unittest.TestCase):
    def test_each_marked_line_is_found_with_its_place_and_text(self) -> None:
        with _checkout({"b.txt": f"first\n  {_DRAFT}\r\nthird\n{_DRAFT}", "a.txt": _DRAFT}) as root:
            found = placeholders.find_all(root)
            self.assertEqual(_places(found), [("a.txt", 1), ("b.txt", 2), ("b.txt", 4)])
            self.assertEqual({placeholder.text for placeholder in found}, {_DRAFT})

    def test_a_marker_missing_its_colon_or_bracket_is_still_found(self) -> None:
        with _checkout({"a.txt": f"[{placeholders.TOKEN} draft]\n{placeholders.TOKEN}: draft\n"}) as root:
            self.assertEqual(_places(placeholders.find_all(root)), [("a.txt", 1), ("a.txt", 2)])

    def test_naming_the_marker_isnt_using_it(self) -> None:
        with _checkout({"a.md": f"Write `{placeholders.MENTION}`.\nWrite `{placeholders.MENTION}`, not {_DRAFT}.\n"}) as root:
            self.assertEqual(_places(placeholders.find_all(root)), [("a.md", 2)])

    def test_a_new_file_counts_and_an_ignored_or_deleted_one_doesnt(self) -> None:
        with _checkout({".gitignore": "/out/\n", "deleted.txt": _DRAFT}) as root:
            _write(root, "new.txt", _DRAFT.encode())
            _write(root, "out/built.txt", _DRAFT.encode())
            os.remove(os.path.join(root, "deleted.txt"))
            self.assertEqual(_places(placeholders.find_all(root)), [("new.txt", 1)])

    def test_a_file_that_isnt_utf8_is_searched_all_the_same(self) -> None:
        with _checkout({}) as root:
            _write(root, "data.bin", b"\xff\x00\n\xfe" + _DRAFT.encode())
            self.assertEqual(_places(placeholders.find_all(root)), [("data.bin", 2)])


class Ownership(unittest.TestCase):
    def test_everything_covers_the_engine_and_every_project_git_tracks(self) -> None:
        with _checkout(_PROJECTS) as root:
            _write(root, "demo/theirs/project.xml", b"<project/>")
            _write(root, "demo/theirs/theirs.cs", _DRAFT.encode())
            self.assertEqual(_places(placeholders.find_all(root)), [("demo/one/one.cs", 1), ("demo/two/two.cs", 1), _ENGINE])

    def test_a_project_of_ours_answers_for_the_engine_and_itself(self) -> None:
        with _checkout(_PROJECTS) as root:
            self.assertEqual(_places(placeholders.find_for_project(root, os.path.join(root, "demo", "one"))), [("demo/one/one.cs", 1), _ENGINE])

    def test_a_link_to_a_project_of_ours_is_that_project(self) -> None:
        with _checkout(_PROJECTS) as root:
            link = os.path.join(os.path.dirname(root), "link")
            try:
                os.symlink(os.path.join(root, "demo", "one"), link, target_is_directory=True)
            except OSError as error:
                self.skipTest(f"this host can't make links: {error}")
            self.assertEqual(_places(placeholders.find_for_project(root, link)), [("demo/one/one.cs", 1), _ENGINE])

    def test_anyone_elses_project_is_never_searched(self) -> None:
        with _checkout(_PROJECTS) as root:
            outside = os.path.join(os.path.dirname(root), "outside")
            inside = os.path.join(root, "demo", "theirs")
            for project in (outside, inside):
                _write(project, "project.xml", b"<project/>")
                _write(project, "theirs.cs", _DRAFT.encode())
                self.assertEqual(placeholders.find_for_project(root, project), [], project)

    def test_a_folder_with_no_project_is_nobodys(self) -> None:
        with _checkout(_PROJECTS) as root:
            self.assertEqual(placeholders.find_for_project(root, os.path.join(root, "src")), [])

    def test_an_engine_copy_that_isnt_a_checkout_owns_no_project(self) -> None:
        # Even one committed into another repository, whose git tracks the engine's own projects too.
        with _checkout({f"vendor/{path}": text for path, text in _PROJECTS.items()}) as outer:
            engine = os.path.join(outer, "vendor")
            self.assertEqual(placeholders.find_for_project(engine, os.path.join(engine, "demo", "one")), [])


if __name__ == "__main__":
    unittest.main()
