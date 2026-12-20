"""Every tool.bat command's command line: each tools/<command>.py declares its arguments as `CLI = cli.Command(...)` and ends in `cli.main(CLI, run)`, and this module is the one place that parses them, answers --help, lists closed vocabularies with what this host can take, and reports a usage error. ARCHITECTURE.md "Build tooling" has the convention.

A closed vocabulary is a function of the host returning every value with its name and, when the host can't take it, why (vocabulary.Entry): the domain module that owns the values owns that judgement, so help and the refusal read the same answer."""

import dataclasses
import os
import sys
from collections.abc import Callable, Sequence
from typing import Any, Generic, TypeVar, cast, overload

from lib import matrix
from lib import provision
from lib import util
from lib.vocabulary import Entry

T = TypeVar("T")

HELP = ("-h", "--help")


class UsageError(Exception):
    """The command line asks for something the command doesn't take: the user's mistake, printed bare with a pointer to --help."""


# A closed vocabulary: every value, with what `host` can take, computed together (availability can depend on the other values, as a row's on the rows it needs).
Vocabulary = Callable[[matrix.Platform], Sequence[Entry[T]]]


@dataclasses.dataclass(frozen=True)
class Choices(Generic[T]):
    """An argument's values as a closed vocabulary. With refuse_unavailable a value this host can't take is a usage error; without, the command takes it and deals with it (test-all reports such rows NOT RUN)."""
    vocabulary: Vocabulary[T]
    refuse_unavailable: bool = False


# How an argument's text becomes its value: a closed vocabulary, or a conversion that raises UsageError on text it can't take.
Values = Choices[T] | Callable[[str], T]


@dataclasses.dataclass(frozen=True, eq=False)
class Positional(Generic[T]):
    name: str
    help: str
    values: Values[T]


@dataclasses.dataclass(frozen=True, eq=False)
class OptionalPositional(Generic[T]):
    """A positional that may be left off, after every required one."""
    name: str
    help: str
    values: Values[T]


@dataclasses.dataclass(frozen=True, eq=False)
class Option(Generic[T]):
    """`--name <value>` (or `--name=<value>`), at most once."""
    name: str
    # What its value is, as usage and help name it: <value_name>.
    value_name: str
    help: str
    values: Values[T]
    hidden: bool = False


@dataclasses.dataclass(frozen=True, eq=False)
class RepeatedOption(Generic[T]):
    """`--name <value>`, any number of times, in order."""
    name: str
    value_name: str
    help: str
    values: Values[T]


@dataclasses.dataclass(frozen=True, eq=False)
class Flag:
    name: str
    help: str
    # A flag the command line must carry: the one way to say what the command does, kept for a second to come (notices --wgpu-native).
    required: bool = False


@dataclasses.dataclass(frozen=True, eq=False)
class Tail:
    """Everything from the first argument past the positionals on, passed through untouched to what the command runs (a game, scons): --help there is theirs, except as the very first argument."""
    name: str
    help: str
    # Words help lists for it, which what it runs takes among others it checks itself (scons's targets, beside its options).
    lists: Vocabulary[str] | None = None


# Any: an argument of any value type; Arguments.__getitem__ is what gives each its type back.
Argument = Positional[Any] | OptionalPositional[Any] | Option[Any] | RepeatedOption[Any] | Flag | Tail

# One run's install preference (provision.Scope), over the stored one; every command that installs takes them (Command.installs).
_SCOPE_OF_FLAG = {
    Flag("--local", "install whatever is missing into this checkout's .tools/, this run, whatever the stored preference (./tool.bat provision)"): provision.Scope.LOCAL,
    Flag("--user", "install whatever is missing user-wide, this run"): provision.Scope.USER,
    Flag("--system", "install whatever is missing through the system's package manager where it has the package, user-wide otherwise, this run"): provision.Scope.SYSTEM,
}
SCOPE_FLAGS: tuple[Flag, ...] = tuple(_SCOPE_OF_FLAG)


def text(value: str) -> str:
    """The conversion of an argument that takes any text, a path say."""
    return value


@dataclasses.dataclass(frozen=True)
class Command:
    # The command's module docstring: what it does, as prose; the usage line is generated.
    doc: str | None
    arguments: Sequence[Argument] = ()
    # The hosts it runs on; None for every host.
    runs_on: tuple[matrix.Platform, ...] | None = None
    # Groups of arguments of which a command line gives at most one: the modes of a command that does several things (provision).
    exclusive: Sequence[Sequence[Argument]] = ()
    # Whether it resolves toolchains (a command with NEEDS, and provision --resolve), and so takes SCOPE_FLAGS, which main turns into provision.SCOPE_ENV for the run.
    installs: bool = False

    def __post_init__(self) -> None:
        if self.installs:
            object.__setattr__(self, "arguments", (*self.arguments, *SCOPE_FLAGS))
            object.__setattr__(self, "exclusive", (*self.exclusive, SCOPE_FLAGS))
        names = [argument.name for argument in self.arguments]
        if len(set(names)) != len(names):
            raise ValueError(f"argument names repeat: {names}")
        positionals = [argument for argument in self.arguments if isinstance(argument, (Positional, OptionalPositional, Tail))]
        kinds = [type(argument) for argument in positionals]
        # Required positionals, then optional ones, then at most one tail: anything else is ambiguous to parse.
        if kinds != sorted(kinds, key=[Positional, OptionalPositional, Tail].index) or kinds.count(Tail) > 1:
            raise ValueError(f"positionals must be required ones, then optional ones, then one tail: {names}")
        # Which word an optional positional or a tail takes first is a guess.
        if OptionalPositional in kinds and Tail in kinds:
            raise ValueError(f"an optional positional and a tail can't both be declared: {names}")
        for group in self.exclusive:
            if any(not any(member is argument for argument in self.arguments) or isinstance(member, (Positional, Tail)) or (isinstance(member, Flag) and member.required) for member in group):
                raise ValueError(f"an exclusive group holds only the command's optional arguments: {[member.name for member in group]}")
        for argument in self.arguments:
            if isinstance(argument, (Option, RepeatedOption, Flag)) and (not argument.name.startswith("--") or argument.name in HELP):
                raise ValueError(f"option {argument.name} must be --name, and not a help option")


class Arguments:
    """A parsed command line, read by the argument objects the command declared."""

    def __init__(self, values: dict[int, object], argv: Sequence[str]) -> None:
        self._values = values
        # The command line as given, for what records it (test-all's timing record).
        self.argv = list(argv)

    @overload
    def __getitem__(self, argument: Positional[T]) -> T: ...
    @overload
    def __getitem__(self, argument: OptionalPositional[T] | Option[T]) -> T | None: ...
    @overload
    def __getitem__(self, argument: RepeatedOption[T]) -> list[T]: ...
    @overload
    def __getitem__(self, argument: Flag) -> bool: ...
    @overload
    def __getitem__(self, argument: Tail) -> list[str]: ...

    def __getitem__(self, argument: object) -> object:
        return self._values[id(argument)]


def current_host() -> matrix.Platform:
    return matrix.Platform.current()


def _host_name(host: matrix.Platform | None) -> str:
    return host.value if host is not None else sys.platform


def runs_here(command: Command, host: matrix.Platform | None) -> bool:
    return command.runs_on is None or host in command.runs_on


def _entries(choices: Choices[T], host: matrix.Platform | None) -> list[Entry[T]]:
    """The vocabulary on `host`; on a host it can't judge (None), every host's values, none marked."""
    if host is not None:
        return list(choices.vocabulary(host))
    seen: dict[str, Entry[T]] = {}
    for platform in matrix.Platform:
        for entry in choices.vocabulary(platform):
            seen.setdefault(entry.name, dataclasses.replace(entry, unavailable=None, note=None))
    return list(seen.values())


# Past this many values an unknown one's error points at --help rather than listing them all on one line.
_LISTED_IN_ERRORS = 12


def _value(name: str, command_name: str, values: Values[T], given: str, host: matrix.Platform | None) -> T:
    if not isinstance(values, Choices):
        return values(given)
    # isinstance can't recover T from the union; it's the same T.
    entries = _entries(cast(Choices[T], values), host)
    for entry in entries:
        if entry.name != given:
            continue
        if entry.unavailable is not None and values.refuse_unavailable:
            raise UsageError(f"{name} {given}: {entry.unavailable}")
        return entry.value
    pointer = f"`./tool.bat {command_name} --help` lists them, with which this host takes"
    if len(entries) > _LISTED_IN_ERRORS:
        raise UsageError(f"unknown {name} '{given}'; {pointer}")
    raise UsageError(f"unknown {name} '{given}' ({', '.join(entry.name for entry in entries)}; {pointer})")


def help_requested(command: Command, args: Sequence[str]) -> bool:
    """Whether --help or -h comes before the tail starts, or first."""
    if args[:1] and args[0] in HELP:
        return True
    return any(arg in HELP for arg in args[:_tail_start(command, args)])


def _tail_start(command: Command, args: Sequence[str]) -> int:
    """Where the tail starts: right after the last positional, options before it skipped with their values (len(args) without a tail). With no positionals, after the command's own options at the start (build's install-scope flags, before scons's)."""
    if not any(isinstance(argument, Tail) for argument in command.arguments):
        return len(args)
    takes_value = {argument.name for argument in command.arguments if isinstance(argument, (Option, RepeatedOption))}
    slots = sum(1 for argument in command.arguments if isinstance(argument, (Positional, OptionalPositional)))
    index = 0
    if slots == 0:
        flags = {argument.name for argument in command.arguments if isinstance(argument, Flag)}
        while index < len(args) and (args[index] in flags or args[index] in takes_value):
            index += 2 if args[index] in takes_value else 1
        return min(index, len(args))
    while index < len(args) and slots > 0:
        arg = args[index]
        if arg in takes_value:
            index += 2
        elif arg.startswith("-") and len(arg) > 1:
            index += 1
        else:
            slots -= 1
            index += 1
    return min(index, len(args))


def parse(command: Command, command_name: str, args: Sequence[str], host: matrix.Platform | None) -> Arguments:
    """The command line's values. Raises UsageError on anything the declaration doesn't take."""
    values: dict[int, object] = {}
    by_name = {argument.name: argument for argument in command.arguments if isinstance(argument, (Option, RepeatedOption, Flag))}
    for argument in command.arguments:
        if isinstance(argument, (RepeatedOption, Tail)):
            values[id(argument)] = []
        elif isinstance(argument, Flag):
            values[id(argument)] = False
        elif isinstance(argument, (OptionalPositional, Option)):
            values[id(argument)] = None
    slots = [argument for argument in command.arguments if isinstance(argument, (Positional, OptionalPositional))]
    tail = next((argument for argument in command.arguments if isinstance(argument, Tail)), None)
    start = _tail_start(command, args)
    seen: set[str] = set()
    # What the command line gave, by argument: a value can be falsy (provision's local is False).
    given: set[int] = set()
    index = 0
    while index < start:
        arg = args[index]
        index += 1
        if arg.startswith("-") and len(arg) > 1:
            name, equals, inline = arg.partition("=")
            option = by_name.get(name)
            if option is None:
                options = " ".join(sorted(other for other, argument in by_name.items() if not (isinstance(argument, Option) and argument.hidden)))
                raise UsageError(f"unknown option {name}" + (f" (options: {options})" if options else " (it takes no options)"))
            if isinstance(option, Flag):
                if equals:
                    raise UsageError(f"{name} takes no value")
                if name in seen:
                    raise UsageError(f"{name} given twice")
                seen.add(name)
                values[id(option)] = True
                given.add(id(option))
                continue
            if not equals:
                if index >= start:
                    raise UsageError(f"{name} needs a value")
                inline = args[index]
                index += 1
            given.add(id(option))
            if isinstance(option, Option):
                if name in seen:
                    raise UsageError(f"{name} given twice")
                seen.add(name)
                values[id(option)] = _value(name, command_name, option.values, inline, host)
            else:
                repeated: list[object] = values[id(option)]  # type: ignore[assignment]
                repeated.append(_value(name, command_name, option.values, inline, host))
            continue
        if not slots:
            raise UsageError(f"unexpected argument '{arg}'")
        slot = slots.pop(0)
        given.add(id(slot))
        values[id(slot)] = _value(f"<{slot.name}>", command_name, slot.values, arg, host)
    missing = [f"<{slot.name}>" for slot in slots if isinstance(slot, Positional)] + [argument.name for argument in command.arguments if isinstance(argument, Flag) and argument.required and not values[id(argument)]]
    if missing:
        raise UsageError("missing " + ", ".join(missing))
    for group in command.exclusive:
        together = [_label(member) for member in group if id(member) in given]
        if len(together) > 1:
            raise UsageError(f"{' and '.join(together)} can't be given together: it takes at most one of {', '.join(_label(member) for member in group)}")
    if tail is not None:
        values[id(tail)] = list(args[start:])
    return Arguments(values, args)


def _optional(argument: Argument) -> bool:
    return not (isinstance(argument, Positional) or (isinstance(argument, Flag) and argument.required))


def usage(command: Command, command_name: str) -> str:
    words = [f"./tool.bat {command_name}"]
    shown = [argument for argument in command.arguments if not (isinstance(argument, Option) and argument.hidden)]
    for argument in shown:
        group = next((group for group in command.exclusive if any(member is argument for member in group)), None)
        if group is None:
            word = _label(argument)
            words.append(f"[{word}]" if _optional(argument) else word)
        elif group[0] is argument:
            words.append("[" + " | ".join(_label(member) for member in group) + "]")
    return " ".join(words)


def _label(argument: Argument) -> str:
    if isinstance(argument, (Positional, OptionalPositional)):
        return f"<{argument.name}>"
    if isinstance(argument, Option):
        return f"{argument.name} <{argument.value_name}>"
    if isinstance(argument, RepeatedOption):
        return f"{argument.name} <{argument.value_name}>..."
    if isinstance(argument, Flag):
        return argument.name
    return f"<{argument.name}>..."


def listing(argument: Argument) -> Choices[Any] | None:
    """The vocabulary help lists for `argument`, if it has one."""
    if isinstance(argument, Tail):
        return None if argument.lists is None else Choices(argument.lists)
    if isinstance(argument, Flag):
        return None
    values = argument.values
    return cast(Choices[Any], values) if isinstance(values, Choices) else None


def help_text(command: Command, command_name: str, host: matrix.Platform | None) -> str:
    """The command's --help on `host`: its usage, what it does, and each argument with every value of its vocabulary, marked where `host` can't take it."""
    lines = [f"usage: {usage(command, command_name)}", ""]
    if command.doc:
        lines += [command.doc.strip(), ""]
    here = runs_here(command, host)
    if not here:
        assert command.runs_on is not None
        lines += [f"It runs on {', '.join(platform.value for platform in command.runs_on)}, not on {_host_name(host)}.", ""]
    shown = [argument for argument in command.arguments if not (isinstance(argument, Option) and argument.hidden)]
    if shown:
        lines.append("Arguments:")
    label_width = max((len(_label(argument)) for argument in shown), default=0)
    for argument in shown:
        lines.append(f"  {_label(argument).ljust(label_width)}  {argument.help}")
        choices = listing(argument)
        if choices is None:
            continue
        entries = _entries(choices, host if here else None)
        width = max((len(entry.name) for entry in entries), default=0)
        for entry in entries:
            mark = f"  not on {_host_name(host)}: {entry.unavailable}" if entry.unavailable is not None else f"  {entry.note}" if entry.note is not None else ""
            lines.append(f"      {entry.name.ljust(width)}{mark}".rstrip())
    return "\n".join(lines)


def main(command: Command, run: Callable[[Arguments], None]) -> None:
    """A command's entry point: answers --help, refuses a host the command doesn't run on and any command line it doesn't take, and hands the rest to `run`. A UsageError `run` raises (a refusal that spans arguments) is reported the same way."""
    name = os.path.splitext(os.path.basename(sys.argv[0]))[0]
    args = sys.argv[1:]
    host = current_host()
    if help_requested(command, args):
        print(help_text(command, name, host))
        sys.exit(0)
    try:
        if not runs_here(command, host):
            assert command.runs_on is not None
            raise UsageError(f"{name} runs on {', '.join(platform.value for platform in command.runs_on)}, not on {_host_name(host)}")
        arguments = parse(command, name, args, host)
        for flag, scope in _SCOPE_OF_FLAG.items():
            if command.installs and arguments[flag]:
                # The environment, not a parameter: every tool command this one runs inherits the run's preference.
                os.environ[provision.SCOPE_ENV] = scope.value
        run(arguments)
    except UsageError as error:
        print(f"Error: {error}\nusage: {usage(command, name)}  (./tool.bat {name} --help has more)")
        sys.exit(1)


def summary(command: Command) -> str:
    """The command's one-line description: its doc's first line, as PEP 257 has docstrings begin."""
    return (command.doc or "").strip().split("\n", 1)[0]


def commands_text(commands: Sequence[tuple[str, Command]], host: matrix.Platform | None) -> str:
    """`./tool.bat --help`: every command, what it does, and whether it runs on `host`."""
    width = max(len(name) for name, _ in commands)
    lines = ["usage: ./tool.bat <command> [<args>...]", "", "Commands (`./tool.bat <command> --help` says what each takes):"]
    for name, command in commands:
        mark = "" if runs_here(command, host) else f" (not on {_host_name(host)})"
        lines.append(f"  {name.ljust(width)}  {summary(command)}{mark}")
    return "\n".join(lines)


def print_commands() -> None:
    """`./tool.bat --help`, as the bootstrap runs it: loads every command, so a command's module must do no real work at import."""
    commands = [(name, util.load_command(name).CLI) for name in util.command_names()]
    print(commands_text(commands, current_host()))
