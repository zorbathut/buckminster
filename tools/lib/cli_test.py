"""Unit tests for the command-line declarations every tool command goes through (lib/cli.py), against fixture commands."""

import contextlib
import io
import os
import unittest
from collections.abc import Sequence
from unittest import mock

from lib import cli
from lib import matrix
from lib import provision
from lib import toolchains
from lib import util
from lib import vocabulary
from lib.arch import Arch

_LINUX = matrix.Host(matrix.Platform.LINUX, Arch.X64)
_WINDOWS = matrix.Host(matrix.Platform.WINDOWS, Arch.X64)


def _test_fruits(host: matrix.Host) -> list[vocabulary.Entry[str]]:
    return [
        vocabulary.Entry("test-apple", "apple-value"),
        vocabulary.Entry("test-durian", "durian-value", None if host == _WINDOWS else "test-only on windows"),
        vocabulary.Entry("test-cherry", "cherry-value", note=None if host == _WINDOWS else "test-cherry note"),
    ]


_FRUIT = cli.Positional("fruit", "a fruit", cli.Choices(_test_fruits, refuse_unavailable=True))
_COUNT = cli.OptionalPositional("count", "how many", int)
_BASKET = cli.Option("--basket", "fruit", "a basket", cli.Choices(_test_fruits))
_ROW = cli.RepeatedOption("--row", "row", "rows", cli.text)
_SECRET = cli.Option("--secret", "text", "internal", cli.text, hidden=True)
_CHECK = cli.Flag("--check", "only check")
_COMMAND = cli.Command(doc="Test-command prose.", arguments=(_FRUIT, _COUNT, _BASKET, _ROW, _SECRET, _CHECK))

_PROJECT = cli.Positional("project", "a project", cli.text)
_GAME = cli.Tail("game-args", "for the game")
_RUN_LIKE = cli.Command(doc=None, arguments=(_PROJECT, _GAME))
_PASS_THROUGH = cli.Command(doc=None, arguments=(_GAME,))


def _main(command: cli.Command, argv: Sequence[str], host: matrix.Host | None = _LINUX) -> tuple[int, str, list[cli.Arguments]]:
    """Runs cli.main as the command `test-cmd` would; returns the exit code (0 when run returned), its output and what run was given."""
    given: list[cli.Arguments] = []
    output = io.StringIO()
    code = 0
    with mock.patch("sys.argv", ["tools/test-cmd.py", *argv]), mock.patch.object(cli, "current_host", return_value=host), contextlib.redirect_stdout(output):
        try:
            cli.main(command, given.append)
        except SystemExit as exit_:
            code = exit_.code if isinstance(exit_.code, int) else 1
    return code, output.getvalue(), given


def _parse(command: cli.Command, args: Sequence[str], host: matrix.Host | None = _LINUX) -> cli.Arguments:
    return cli.parse(command, "test-cmd", args, host)


class Help(unittest.TestCase):
    def test_help_and_h_exit_zero_without_running(self) -> None:
        for flag in cli.HELP:
            for argv in ([flag], ["test-apple", flag], ["test-nonsense", "--bogus", flag]):
                with self.subTest(argv=argv):
                    code, output, given = _main(_COMMAND, argv)
                    self.assertEqual(code, 0)
                    self.assertEqual(given, [])
                    self.assertIn("Test-command prose.", output)

    def test_help_lists_every_value_and_marks_what_the_host_cannot_take(self) -> None:
        linux = cli.help_text(_COMMAND, "test-cmd", _LINUX)
        windows = cli.help_text(_COMMAND, "test-cmd", _WINDOWS)
        for text in (linux, windows):
            self.assertIn("test-apple", text)
            self.assertIn("test-durian", text)
        self.assertIn("test-only on windows", linux)
        self.assertNotIn("test-only on windows", windows)
        self.assertIn("test-cherry note", linux)
        self.assertNotIn("test-cherry note", windows)

    def test_hidden_options_stay_out_of_help_and_usage(self) -> None:
        self.assertNotIn("--secret", cli.help_text(_COMMAND, "test-cmd", _LINUX))

    def test_the_usage_line_names_every_shown_argument(self) -> None:
        line = cli.usage(_COMMAND, "test-cmd")
        for name in ("<fruit>", "<count>", "--basket", "--row", "--check"):
            self.assertIn(name, line)
        self.assertIn("<game-args>", cli.usage(_RUN_LIKE, "test-cmd"))

    def test_help_inside_a_tail_is_the_tails(self) -> None:
        code, _, given = _main(_RUN_LIKE, ["test-project", "--help"])
        self.assertEqual(code, 0)
        self.assertEqual(given[0][_GAME], ["--help"])
        self.assertEqual(_main(_RUN_LIKE, ["--help"])[2], [])

    def test_help_first_is_the_tools_even_where_the_tail_starts_at_once(self) -> None:
        self.assertEqual(_main(_PASS_THROUGH, ["--help"])[2], [])
        self.assertEqual(_main(_PASS_THROUGH, ["-j", "8", "--help"])[2][0][_GAME], ["-j", "8", "--help"])


class Parse(unittest.TestCase):
    def test_values_come_back_by_their_declarations(self) -> None:
        parsed = _parse(_COMMAND, ["test-apple", "3", "--basket=test-durian", "--row", "a", "--row", "b", "--secret", "x", "--check"])
        self.assertEqual(parsed[_FRUIT], "apple-value")
        self.assertEqual(parsed[_COUNT], 3)
        self.assertEqual(parsed[_BASKET], "durian-value")
        self.assertEqual(parsed[_ROW], ["a", "b"])
        self.assertEqual(parsed[_SECRET], "x")
        self.assertTrue(parsed[_CHECK])

    def test_absent_arguments_have_their_absent_values(self) -> None:
        parsed = _parse(_COMMAND, ["test-apple"])
        self.assertIsNone(parsed[_COUNT])
        self.assertIsNone(parsed[_BASKET])
        self.assertEqual(parsed[_ROW], [])
        self.assertFalse(parsed[_CHECK])

    def test_an_unknown_value_lists_the_vocabulary_and_points_at_help(self) -> None:
        code, output, given = _main(_COMMAND, ["test-banana"])
        self.assertEqual(code, 1)
        self.assertEqual(given, [])
        self.assertIn("test-apple", output)
        self.assertIn("test-durian", output)
        self.assertIn("--help", output)

    def test_an_unavailable_value_is_refused_with_its_reason_only_where_declared(self) -> None:
        with self.assertRaises(cli.UsageError) as refused:
            _parse(_COMMAND, ["test-durian"])
        self.assertIn("test-only on windows", str(refused.exception))
        self.assertEqual(_parse(_COMMAND, ["test-durian"], _WINDOWS)[_FRUIT], "durian-value")
        self.assertEqual(_parse(_COMMAND, ["test-apple", "--basket", "test-durian"])[_BASKET], "durian-value")

    def test_malformed_command_lines_are_usage_errors(self) -> None:
        for args in ([], ["test-apple", "--chec"], ["test-apple", "--check", "--check"], ["test-apple", "--basket"], ["test-apple", "--basket", "test-apple", "--basket", "test-apple"], ["test-apple", "1", "2"], ["test-apple", "--check=yes"]):
            with self.subTest(args=args), self.assertRaises(cli.UsageError):
                _parse(_COMMAND, args)

    def test_a_conversion_error_is_a_usage_error(self) -> None:
        def port(text: str) -> int:
            if not text.isdigit():
                raise cli.UsageError(f"test port {text}")
            return int(text)

        command = cli.Command(doc=None, arguments=(cli.Positional("port", "a port", port),))
        self.assertEqual(_main(command, ["x"])[0], 1)
        self.assertEqual(_main(command, ["80"])[2][0][command.arguments[0]], 80)  # type: ignore[index]

    def test_a_repeated_option_takes_inline_values_too(self) -> None:
        self.assertEqual(_parse(_COMMAND, ["test-apple", "--row=a", "--row", "b"])[_ROW], ["a", "b"])

    def test_a_host_no_platform_names_takes_every_value(self) -> None:
        self.assertEqual(_parse(_COMMAND, ["test-durian"], None)[_FRUIT], "durian-value")

    def test_a_long_vocabulary_is_pointed_at_rather_than_listed(self) -> None:
        def many(host: matrix.Host) -> list[vocabulary.Entry[int]]:
            return [vocabulary.Entry(f"test-{index}", index) for index in range(40)]

        command = cli.Command(doc=None, arguments=(cli.Positional("number", "a number", cli.Choices(many)),))
        with self.assertRaises(cli.UsageError) as refused:
            _parse(command, ["test-nope"])
        self.assertNotIn("test-39", str(refused.exception))
        self.assertIn("--help", str(refused.exception))

    def test_a_required_flag_must_be_given_and_shows_unbracketed(self) -> None:
        flag = cli.Flag("--test-mode", "the mode", required=True)
        command = cli.Command(doc=None, arguments=(flag,))
        with self.assertRaises(cli.UsageError):
            _parse(command, [])
        self.assertTrue(_parse(command, ["--test-mode"])[flag])
        self.assertNotIn("[--test-mode]", cli.usage(command, "test-cmd"))

    def test_an_exclusive_group_takes_at_most_one_and_shows_as_alternatives(self) -> None:
        command = cli.Command(doc=None, arguments=(_COUNT, _BASKET, _CHECK), exclusive=((_COUNT, _BASKET, _CHECK),))
        for args in (["1", "--check"], ["0", "--check"], ["--basket", "test-apple", "--check"]):
            with self.subTest(args=args), self.assertRaises(cli.UsageError):
                _parse(command, args)
        self.assertTrue(_parse(command, ["--check"])[_CHECK])
        self.assertIsNone(_parse(command, [])[_COUNT])
        self.assertIn("|", cli.usage(command, "test-cmd"))

    def test_the_tail_takes_everything_past_the_positionals(self) -> None:
        parsed = _parse(_RUN_LIKE, ["test-project", "--headless", "x"])
        self.assertEqual(parsed[_PROJECT], "test-project")
        self.assertEqual(parsed[_GAME], ["--headless", "x"])
        self.assertEqual(_parse(_PASS_THROUGH, ["-j", "8", "build-rust"])[_GAME], ["-j", "8", "build-rust"])

    def test_options_before_the_positionals_are_the_commands_and_after_them_the_tails(self) -> None:
        option = cli.Option("--test-opt", "value", "an option", cli.text)
        command = cli.Command(doc=None, arguments=(option, _PROJECT, _GAME))
        parsed = _parse(command, ["--test-opt", "v", "test-project", "--test-opt", "w"])
        self.assertEqual(parsed[option], "v")
        self.assertEqual(parsed[_GAME], ["--test-opt", "w"])

    def test_a_usage_error_raised_by_run_is_reported_as_one(self) -> None:
        def refuse(arguments: cli.Arguments) -> None:
            raise cli.UsageError("test refusal")

        output = io.StringIO()
        with mock.patch("sys.argv", ["tools/test-cmd.py", "test-apple"]), mock.patch.object(cli, "current_host", return_value=_LINUX), contextlib.redirect_stdout(output), self.assertRaises(SystemExit) as exit_:
            cli.main(_COMMAND, refuse)
        self.assertEqual(exit_.exception.code, 1)
        self.assertIn("test refusal", output.getvalue())


class Hosts(unittest.TestCase):
    _WINDOWS_ONLY = cli.Command(doc=None, arguments=(_FRUIT,), runs_on=(_WINDOWS.platform,))

    def test_a_command_refuses_a_host_it_does_not_run_on(self) -> None:
        for host in (_LINUX, None):
            with self.subTest(host=host):
                code, output, given = _main(self._WINDOWS_ONLY, ["test-apple"], host)
                self.assertEqual(code, 1)
                self.assertEqual(given, [])
                self.assertIn(_WINDOWS.platform.value, output)

    def test_its_help_there_says_so_and_lists_the_values_unmarked(self) -> None:
        code, output, _ = _main(self._WINDOWS_ONLY, ["--help"], _LINUX)
        self.assertEqual(code, 0)
        self.assertIn("test-durian", output)
        self.assertNotIn("test-only on windows", output)
        self.assertIn(_WINDOWS.platform.value, output)


class Declarations(unittest.TestCase):
    def test_misordered_or_misnamed_arguments_are_refused(self) -> None:
        with self.assertRaises(ValueError):
            cli.Command(doc=None, arguments=(_COUNT, _FRUIT))
        with self.assertRaises(ValueError):
            cli.Command(doc=None, arguments=(_GAME, _FRUIT))
        with self.assertRaises(ValueError):
            cli.Command(doc=None, arguments=(cli.Flag("-x", "short"),))
        with self.assertRaises(ValueError):
            cli.Command(doc=None, arguments=(cli.Flag("--help", "help"),))
        with self.assertRaises(ValueError):
            cli.Command(doc=None, arguments=(_COUNT, _GAME))
        with self.assertRaises(ValueError):
            cli.Command(doc=None, arguments=(_FRUIT, _CHECK), exclusive=((_FRUIT, _CHECK),))


class InstallScopeFlags(unittest.TestCase):
    def setUp(self) -> None:
        environment = mock.patch.dict("os.environ")
        environment.start()
        self.addCleanup(environment.stop)

    def test_a_flag_sets_the_runs_install_scope_and_two_are_refused(self) -> None:
        command = cli.Command(doc=None, arguments=(_CHECK,), installs=True)
        for flag, scope in [("--local", provision.Scope.LOCAL), ("--user", provision.Scope.USER), ("--system", provision.Scope.SYSTEM)]:
            os.environ.pop(provision.SCOPE_ENV, None)
            code, _, given = _main(command, [flag, "--check"])
            self.assertEqual((code, len(given)), (0, 1))
            self.assertEqual(os.environ[provision.SCOPE_ENV], scope.value)
        os.environ.pop(provision.SCOPE_ENV, None)
        code, _, given = _main(command, ["--local", "--system"])
        self.assertEqual((code, given), (1, []))
        _main(command, ["--check"])
        self.assertNotIn(provision.SCOPE_ENV, os.environ)

    def test_a_command_that_doesnt_install_refuses_them(self) -> None:
        code, _, given = _main(cli.Command(doc=None, arguments=(_CHECK,)), ["--local"])
        self.assertEqual((code, given), (1, []))

    def test_with_only_a_tail_they_lead_and_the_rest_passes_through(self) -> None:
        command = cli.Command(doc=None, arguments=(_GAME,), installs=True)
        arguments = _parse(command, ["--user", "-c", "--system"])
        self.assertEqual(arguments[_GAME], ["-c", "--system"])
        self.assertEqual(_parse(_PASS_THROUGH, ["--user"])[_GAME], ["--user"])

    def test_every_command_that_resolves_toolchains_takes_them(self) -> None:
        for name in util.command_names():
            if toolchains.command_needs(name) is not None:
                self.assertTrue(util.load_command(name).CLI.installs, f"tools/{name}.py has NEEDS, so its CLI needs installs=True")


class TailOnly(unittest.TestCase):
    def test_the_commands_own_options_may_lead_and_the_rest_passes_through(self) -> None:
        command = cli.Command(doc=None, arguments=(_CHECK, _GAME))
        arguments = _parse(command, ["--check", "-c", "--check"])
        self.assertTrue(arguments[_CHECK])
        self.assertEqual(arguments[_GAME], ["-c", "--check"])
        self.assertEqual(_parse(_PASS_THROUGH, ["--check"])[_GAME], ["--check"])


if __name__ == "__main__":
    unittest.main()
