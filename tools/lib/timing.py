"""Where a tool run's time goes: spans that processes write as they go, which test-all's per-run record (lib/timingrecord.py) is built from. See ARCHITECTURE.md "Where test-all's time goes".

A span is a named stretch of one process's work. `span(name)` appends a begin line and an end line to the JSONL file SINK_ENV names, so a process killed mid-span still leaves its begin. With no sink set, spans record nothing: timing is telemetry a caller opts into, not part of what the code does, and a sink that can't be written is reported and then ignored. A process's children inherit its sink and its open span (PARENT_ENV), so a scons run's targets land in the spans of whoever started it (test-all's build, or a row that runs scons itself), nested under the span that ran scons.

Every stamp is time.monotonic(), which is system-wide on one machine, so the reader subtracts its own anchor from stamps other processes wrote."""

import contextlib
import dataclasses
import functools
import json
import os
import re
import secrets
import sys
import time
from collections.abc import Callable, Generator, Mapping, Sequence
from typing import ParamSpec, Protocol, TypeVar

P = ParamSpec("P")
R = TypeVar("R")

# The JSONL file spans are written to; unset, they record nothing.
SINK_ENV = "BUCKMINSTER_TIMING_SINK"
# The innermost open span's id, set while it's open so that spans of the processes it starts name it as their parent.
PARENT_ENV = "BUCKMINSTER_TIMING_PARENT"
# Where test-all writes its record instead of the checkout's history (build/worker.py sets it). A contract between harness versions: the worker that sets it is the client's, the test-all that reads it the tested commit's.
RECORD_ENV = "BUCKMINSTER_TIMING_RECORD"

# Span ids: unique within a sink, whatever processes share it and however pids are reused.
_process_token = secrets.token_hex(4)
_next_id = 0
# A sink this process couldn't write: reported once, then left alone, since timing mustn't decide what the code it times does.
_sink_failed = False


@dataclasses.dataclass
class Span:
    """An open span, which the caller may mark failed before it ends; ending by an exception marks it failed too."""
    ok: bool = True


@contextlib.contextmanager
def span(name: str) -> Generator[Span, None, None]:
    global _next_id
    sink = os.environ.get(SINK_ENV)
    handle = Span()
    if not sink or _sink_failed:
        yield handle
        return
    ident = f"{os.getpid()}-{_process_token}-{_next_id}"
    _next_id += 1
    parent = os.environ.get(PARENT_ENV)
    _append(sink, {"event": "begin", "id": ident, "parent": parent, "name": name, "t": time.monotonic()})
    os.environ[PARENT_ENV] = ident
    try:
        yield handle
    except BaseException:
        handle.ok = False
        raise
    finally:
        if parent is None:
            os.environ.pop(PARENT_ENV, None)
        else:
            os.environ[PARENT_ENV] = parent
        _append(sink, {"event": "end", "id": ident, "ok": handle.ok, "t": time.monotonic()})


def timed(name: str) -> Callable[[Callable[P, R]], Callable[P, R]]:
    """Makes each call of the function a span, failed when the call raises."""

    def decorate(function: Callable[P, R]) -> Callable[P, R]:
        @functools.wraps(function)
        def wrapper(*args: P.args, **kwargs: P.kwargs) -> R:
            with span(name):
                return function(*args, **kwargs)

        return wrapper

    return decorate


def timed_passed(name: str) -> Callable[[Callable[P, bool]], Callable[P, bool]]:
    """timed, for a function that returns its verdict, True for a pass."""

    def decorate(function: Callable[P, bool]) -> Callable[P, bool]:
        @functools.wraps(function)
        def wrapper(*args: P.args, **kwargs: P.kwargs) -> bool:
            with span(name) as handle:
                handle.ok = function(*args, **kwargs)
            return handle.ok

        return wrapper

    return decorate


class Judged(Protocol):
    """A driver's outcome that carries its verdict as reasons for failing: none is a pass."""

    @property
    def reasons(self) -> list[str]: ...


J = TypeVar("J", bound=Judged)


def timed_judged(name: str) -> Callable[[Callable[P, J]], Callable[P, J]]:
    """timed, for a function that reports failure in its outcome's reasons rather than by raising."""

    def decorate(function: Callable[P, J]) -> Callable[P, J]:
        @functools.wraps(function)
        def wrapper(*args: P.args, **kwargs: P.kwargs) -> J:
            with span(name) as handle:
                outcome = function(*args, **kwargs)
                handle.ok = not outcome.reasons
                return outcome

        return wrapper

    return decorate


def _append(sink: str, line: Mapping[str, object]) -> None:
    global _sink_failed
    if _sink_failed:
        return
    try:
        with open(sink, "a", encoding="utf-8", newline="\n") as handle:
            handle.write(json.dumps(line, sort_keys=True) + "\n")
    except OSError as error:
        _sink_failed = True
        print(f"warning: couldn't write timing spans to {sink}, so this process records no more: {error}", flush=True)


def read_spans(sink: str, anchor: float) -> list[dict[str, object]]:
    """The spans a sink holds, in the order they began, each with its start as an offset from `anchor` (a time.monotonic() stamp), its seconds and ok (None for a span that never ended), and its depth below the outermost span of the sink's that contains it. A missing sink holds none: nothing in the process that would have written it opened a span. A line that can't be read (torn by a full disk, say) is dropped with a warning rather than failing the run it describes."""
    if not os.path.exists(sink):
        return []
    spans: list[dict[str, object]] = []
    begun: dict[str, tuple[dict[str, object], float]] = {}
    with open(sink, encoding="utf-8") as handle:
        for number, line in enumerate(handle, 1):
            try:
                event = json.loads(line)
                if event["event"] == "begin":
                    parent = begun.get(event["parent"]) if event["parent"] is not None else None
                    entry: dict[str, object] = {"name": event["name"], "start": _seconds(event["t"] - anchor), "seconds": None, "ok": None, "depth": 0 if parent is None else int(str(parent[0]["depth"])) + 1}
                    spans.append(entry)
                    begun[event["id"]] = (entry, event["t"])
                elif event["event"] == "end":
                    entry, began = begun[event["id"]]
                    entry["seconds"] = _seconds(event["t"] - began)
                    entry["ok"] = event["ok"]
                else:
                    raise ValueError(f"an event of unknown kind {event['event']!r}")
            except (ValueError, KeyError, TypeError) as error:
                print(f"warning: dropped line {number} of the timing spans {sink}: {error!r}", flush=True)
    return spans


def _seconds(value: float) -> float:
    return round(value, 3)


# cargo's hash suffix on a test binary's name, which changes with every build of it.
_CARGO_HASH = re.compile(r"-[0-9a-f]{16}(?=$|\.)")


def label(text: str, root: str) -> str:
    """A span name that's the same in every checkout and on every build: paths under `root` relative to it, the tool's own Python as `python`, and cargo's hash suffixes dropped."""
    text = text.replace(sys.executable, "python")
    # Paths under the root relative to it, their parts joined with / on every host, so a Windows checkout's are named as a Linux one's.
    text = re.sub(re.escape(root) + r"[\\/](\S*)", lambda match: match.group(1).replace("\\", "/"), text).replace(root, ".")
    return _CARGO_HASH.sub("", text)


def command_label(command: Sequence[str], root: str) -> str:
    """A command line's span name (label), its program by name alone: a provisioned cargo or dotnet sits at a path of its own on every machine."""
    program = command[0] if command[0] == sys.executable else os.path.splitext(os.path.basename(command[0]))[0]
    return label(" ".join([program, *command[1:]]), root)
