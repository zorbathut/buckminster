"""Meta-tests over every tool.bat command (tools/*.py): each declares its command line for lib/cli.py and goes through cli.main, so --help, vocabulary listings and usage errors can't be forgotten."""

import os
import re
import sys
import unittest
from types import ModuleType

from lib import bootstrap
from lib import cli
from lib import matrix
from lib import util
from lib.arch import Arch

_TOOLS = os.path.join(util.repo_root(), "tools")


def _commands() -> list[tuple[str, ModuleType, str]]:
    commands: list[tuple[str, ModuleType, str]] = []
    for name in util.command_names():
        with open(os.path.join(_TOOLS, f"{name}.py"), encoding="utf-8") as handle:
            commands.append((name, util.load_command(name), handle.read()))
    return commands


class Commands(unittest.TestCase):
    commands: list[tuple[str, ModuleType, str]] = []

    @classmethod
    def setUpClass(cls) -> None:
        cls.commands = _commands()

    def test_every_command_declares_its_command_line_and_goes_through_cli_main(self) -> None:
        for name, module, source in self.commands:
            with self.subTest(command=name):
                self.assertIsInstance(getattr(module, "CLI", None), cli.Command)
                self.assertRegex(source, r'\nif __name__ == "__main__":\n    cli\.main\(CLI, run\)\n$')
                self.assertNotIn("sys.argv", source)

    def test_every_commands_help_renders_on_every_host_with_a_line_for_every_value(self) -> None:
        for name, module, _ in self.commands:
            command: cli.Command = module.CLI
            for host in (*matrix.HOSTS, None):
                with self.subTest(command=name, host=host):
                    listed = {line.split()[0] for line in cli.help_text(command, name, host).splitlines() if line.startswith("      ")}
                    for argument in command.arguments:
                        choices = cli.listing(argument)
                        if choices is None or (isinstance(argument, cli.Option) and argument.hidden):
                            continue
                        for each in matrix.HOSTS:
                            self.assertLessEqual({entry.name for entry in choices.vocabulary(each)}, listed)

    def test_every_doc_opens_with_a_summary_line_and_writes_no_usage_line(self) -> None:
        for name, module, _ in self.commands:
            with self.subTest(command=name):
                doc: str = module.CLI.doc or ""
                lines = doc.strip().split("\n")
                self.assertTrue(lines[0].strip(), "has no summary line")
                self.assertTrue(len(lines) == 1 or not lines[1].strip(), "its summary line isn't followed by a blank line")
                self.assertIsNone(re.search(r"\./tool\.bat " + re.escape(name) + r"(?![\w-])", doc), "writes its own usage line")


class Listing(unittest.TestCase):
    def test_the_listing_names_each_command_with_its_summary_and_marks_one_that_does_not_run_here(self) -> None:
        commands = [("test-anywhere", cli.Command(doc="Test summary one.\n\nMore.")), ("test-windows", cli.Command(doc="Test summary two.", runs_on=(matrix.Platform.WINDOWS,)))]
        linux = cli.commands_text(commands, matrix.Host(matrix.Platform.LINUX, Arch.X64)).splitlines()
        windows = cli.commands_text(commands, matrix.Host(matrix.Platform.WINDOWS, Arch.X64)).splitlines()
        line = {name: [text for text in linux if name in text][0] for name, _ in commands}
        self.assertIn("Test summary one.", line["test-anywhere"])
        self.assertNotIn("More.", "\n".join(linux))
        self.assertIn([text for text in windows if "test-anywhere" in text][0], linux)
        self.assertNotIn([text for text in windows if "test-windows" in text][0], linux)


class Bootstrap(unittest.TestCase):
    def test_the_bootstrap_takes_the_help_options_the_commands_do(self) -> None:
        # The bootstrap runs before the venv, so it can't import cli.
        self.assertEqual(bootstrap.HELP, cli.HELP)


class Utf8Mode(unittest.TestCase):
    # ARCHITECTURE.md "Build tooling": the tools decode text as UTF-8 on every OS. These tests run inside a command, so they see what a command does.
    def test_commands_run_in_utf8_mode(self) -> None:
        self.assertEqual(sys.flags.utf8_mode, 1)

    def test_tool_bat_starts_the_bootstrap_in_utf8_mode_from_both_shells(self) -> None:
        with open(os.path.join(util.repo_root(), "tool.bat"), encoding="utf-8") as handle:
            launches = [line for line in handle.read().splitlines() if "bootstrap.py" in line]
        self.assertEqual(len(launches), 2, launches)
        for line in launches:
            self.assertIn(" -X utf8 ", line)


class TestAllRows(unittest.TestCase):
    def test_help_marks_a_row_exactly_when_running_it_by_name_reports_it_not_run(self) -> None:
        test_all = util.load_command("test-all")
        rows: list[matrix.Row[object]] = test_all.ROWS
        for host in matrix.HOSTS:
            marked = {entry.name: entry.unavailable for entry in test_all.ROW.values.vocabulary(host)}
            for row in rows:
                with self.subTest(host=host, row=row.name):
                    self.assertEqual(marked[row.name], matrix.unrunnable(matrix.select(rows, [], [row.name]), host.platform).get(row.name))

    def test_a_row_the_host_cant_run_is_taken_by_name(self) -> None:
        test_all = util.load_command("test-all")
        rows: list[matrix.Row[object]] = test_all.ROWS
        for host in matrix.HOSTS:
            for name in sorted(matrix.unrunnable(rows, host.platform)):
                with self.subTest(host=host, row=name):
                    self.assertEqual(cli.parse(test_all.CLI, "test-all", ["--row", name], host)[test_all.ROW], [name])

if __name__ == "__main__":
    unittest.main()
