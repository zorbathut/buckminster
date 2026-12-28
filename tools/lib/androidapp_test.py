"""Unit tests for an Android app's content archive, for reading what it prints out of Android's log, and for what Android says became of it. The log's lines and dumpsys's have the shape the emulator's Android prints them in."""

import os
import tempfile
import unittest
import zipfile

from lib import androidapp
from lib import util

_SOURCES = {
    os.path.join("src", "host-android-app", "cs", "GameActivity.cs"): [f'Name = "{androidapp.ACTIVITY}"', f'"{androidapp.ARGUMENTS_EXTRA}"'],
    os.path.join("src", "host-android", "cs", "HostAndroid.cs"): [f'"{androidapp.CONTENT_ARCHIVE}"', f'"{androidapp.CONTENT_DIGEST}"'],
    os.path.join("src", "host-android", "rust", "streams.rs"): [f'"{androidapp.STDOUT_TAG}"', f'"{androidapp.STDERR_TAG}"'],
}


class Names(unittest.TestCase):
    def test_the_host_goes_by_the_same_ones(self) -> None:
        for path, names in _SOURCES.items():
            with open(os.path.join(util.repo_root(), path), encoding="utf-8") as handle:
                source = handle.read()
            for name in names:
                self.assertIn(name, source, path)


class WriteContent(unittest.TestCase):
    def _written(self, files: dict[str, str]) -> tuple[bytes, str]:
        with tempfile.TemporaryDirectory() as root:
            content, package = os.path.join(root, "content"), os.path.join(root, "package")
            os.makedirs(package)
            for name, text in files.items():
                path = os.path.join(content, *name.split("/"))
                os.makedirs(os.path.dirname(path), exist_ok=True)
                with open(path, "w", encoding="utf-8") as handle:
                    handle.write(text)
            androidapp.write_content(content, package)
            with open(os.path.join(package, androidapp.CONTENT_ARCHIVE), "rb") as archive, open(os.path.join(package, androidapp.CONTENT_DIGEST), encoding="utf-8") as digest:
                return archive.read(), digest.read()

    def test_only_what_the_files_hold_changes_the_digest(self) -> None:
        archive, digest = self._written({"a.txt": "a", "deep/b.txt": "b"})
        # Written the other way around, at another time.
        self.assertEqual(self._written({"deep/b.txt": "b", "a.txt": "a"}), (archive, digest))
        self.assertNotEqual(self._written({"a.txt": "a", "deep/b.txt": "B"})[1], digest)
        self.assertNotEqual(self._written({"a.txt": "a", "deep/c.txt": "b"})[1], digest)

    def test_the_archive_holds_the_files_by_their_paths(self) -> None:
        with tempfile.TemporaryDirectory() as root:
            path = os.path.join(root, "content.zip")
            with open(path, "wb") as handle:
                handle.write(self._written({"deep/b.txt": "b", "a.txt": "a"})[0])
            with zipfile.ZipFile(path) as archive:
                self.assertEqual(archive.namelist(), ["a.txt", "deep/b.txt"])
                self.assertEqual(archive.read("deep/b.txt"), b"b")

    def test_a_project_that_lost_its_content_leaves_none_in_the_package(self) -> None:
        with tempfile.TemporaryDirectory() as package:
            for name in (androidapp.CONTENT_ARCHIVE, androidapp.CONTENT_DIGEST):
                open(os.path.join(package, name), "w", encoding="utf-8").close()
            androidapp.write_content(None, package)
            self.assertEqual(os.listdir(package), [])


class Streams(unittest.TestCase):
    def _of(self, *messages: str) -> androidapp.Stream:
        stream = androidapp.Stream()
        for message in messages:
            stream.add(message)
        return stream

    def test_lines_come_out_whole_whatever_they_were_cut_into(self) -> None:
        stream = self._of("1|first", "2+a long|", "3+er", "4| one", "5|")
        self.assertEqual(stream.text(), "first\na long|er one\n\n")
        self.assertEqual(stream.missing, [])

    def test_a_message_read_twice_counts_once(self) -> None:
        self.assertEqual(self._of("1|a", "2|b", "1|a", "2|b", "3|c").text(), "a\nb\nc\n")

    def test_what_the_log_dropped_is_told(self) -> None:
        stream = self._of("2|b", "3+c", "7|g")
        self.assertEqual(stream.text(), "b\nc\ng\n")
        self.assertEqual(stream.missing, ["1", "4 to 6"])

    # RunningApp.follow copies what comes after what it copied.
    def test_text_only_ever_grows(self) -> None:
        stream = self._of("1|a", "2+b")
        before = stream.text()
        stream.add("4|d")
        self.assertTrue(stream.text().startswith(before))

    def test_a_message_that_isnt_numbered_is_refused(self) -> None:
        with self.assertRaises(ValueError):
            self._of("hello")


class LogLines(unittest.TestCase):
    def test_a_line_gives_its_tag_and_message(self) -> None:
        parsed = androidapp.LOG_LINE.match("         1766877979.664  2845  2867 I buckminster-out: 4|[Info] cs ./x.cs:1 a: b")
        assert parsed is not None
        self.assertEqual((parsed["time"], parsed["pid"], parsed["tag"], parsed["message"]), ("1766877979.664", "2845", "buckminster-out", "4|[Info] cs ./x.cs:1 a: b"))

    def test_an_empty_message_is_one(self) -> None:
        parsed = androidapp.LOG_LINE.match("1766877979.664  2845  2867 W buckminster-err: 4|")
        assert parsed is not None
        self.assertEqual(parsed["message"], "4|")

    def test_logcats_headings_are_none(self) -> None:
        self.assertIsNone(androidapp.LOG_LINE.match("--------- beginning of main"))


_EXIT_INFO = """package: com.example
  Historical Process Exit for uid=10216
      ApplicationExitInfo #0:
        timestamp=2026-12-27 17:32:58.491 pid=8229 realUid=10216 packageUid=10216 definingUid=10216 user=0
        process=com.example reason=5 (CRASH(NATIVE)) subreason=0 (UNKNOWN) status=6
        importance=100 pss=0.00 rss=212MB description=crash state=empty trace=null
      ApplicationExitInfo #1:
        timestamp=2026-12-27 17:31:55.465 pid=822 realUid=10216 packageUid=10216 definingUid=10216 user=0
        process=com.example reason=2 (SIGNALED) subreason=0 (UNKNOWN) status=9
        importance=100 pss=0.00 rss=212MB description=null state=empty trace=null
"""


class ExitReason(unittest.TestCase):
    def test_each_process_has_its_own(self) -> None:
        self.assertRegex(androidapp.exit_reason(_EXIT_INFO, 8229) or "", r"^reason=5 \(CRASH\(NATIVE\)\)")
        self.assertRegex(androidapp.exit_reason(_EXIT_INFO, 822) or "", r"^reason=2 \(SIGNALED\)")
        self.assertIsNone(androidapp.exit_reason(_EXIT_INFO, 82))


class StartCommand(unittest.TestCase):
    def test_arguments_reach_the_game_apart(self) -> None:
        # The device's shell would split at spaces.
        command = androidapp.start_command("com.example", ["--headless", "a b"], fresh=True)
        self.assertIn("--esa buckminster.args '--headless,a b'", command)
        self.assertIn(" -S ", command)

    def test_arguments_the_launch_would_change_are_refused(self) -> None:
        for argument in ("a,b", "a\\"):
            with self.assertRaises(androidapp.LaunchError):
                androidapp.start_command("com.example", [argument], fresh=True)

    def test_a_launch_as_the_icon_makes_it_has_none(self) -> None:
        command = androidapp.start_command("com.example", [], fresh=False)
        self.assertNotIn("--esa", command)
        self.assertNotIn(" -S ", command)


if __name__ == "__main__":
    unittest.main()
