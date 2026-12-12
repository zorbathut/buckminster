"""Meta-tests over every tool.bat command (tools/*.py): each declares its command line for lib/cli.py and goes through cli.main, so --help, vocabulary listings and usage errors can't be forgotten."""

import os
import re
import unittest
from types import ModuleType

from lib import cli
from lib import matrix
from lib import util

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
            for host in (*matrix.Platform, None):
                with self.subTest(command=name, host=host):
                    listed = {line.split()[0] for line in cli.help_text(command, name, host).splitlines() if line.startswith("      ")}
                    for argument in command.arguments:
                        choices = cli.listing(argument)
                        if choices is None or (isinstance(argument, cli.Option) and argument.hidden):
                            continue
                        for platform in matrix.Platform:
                            self.assertLessEqual({entry.name for entry in choices.vocabulary(platform)}, listed)

    def test_every_doc_opens_with_a_summary_line_and_writes_no_usage_line(self) -> None:
        for name, module, _ in self.commands:
            with self.subTest(command=name):
                doc: str = module.CLI.doc or ""
                lines = doc.strip().split("\n")
                self.assertTrue(lines[0].strip(), "has no summary line")
                self.assertTrue(len(lines) == 1 or not lines[1].strip(), "its summary line isn't followed by a blank line")
                self.assertIsNone(re.search(r"\./tool\.bat " + re.escape(name) + r"(?![\w-])", doc), "writes its own usage line")


class TestAllRows(unittest.TestCase):
    def test_help_marks_a_row_exactly_when_running_it_by_name_reports_it_not_run(self) -> None:
        test_all = util.load_command("test-all")
        rows: list[matrix.Row[object]] = test_all.ROWS
        for host in matrix.Platform:
            marked = {entry.name: entry.unavailable for entry in test_all.ROW.values.vocabulary(host)}
            for row in rows:
                with self.subTest(host=host, row=row.name):
                    self.assertEqual(marked[row.name], matrix.unrunnable(matrix.select(rows, [], [row.name]), host).get(row.name))


if __name__ == "__main__":
    unittest.main()
