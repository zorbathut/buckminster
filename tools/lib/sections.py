"""Concurrent sections for test-all: each section runs in a forked child of its own, in its own process group, with its output going to a log of its own, and the parent prints the logs whole in the sections' declared order.

Children rather than threads: wasmbrowser's CDP pipe dup2s over the process's fds 3 and 4, so two browser sections in threads would break each other's pipes, and every subprocess a section starts inherits fd 1, so threads' output would interleave. Bare fork rather than multiprocessing: the scheduler needs each child's process group and fds in its own hands, and multiprocessing's pools and pipes would add threads to the parent, which fork needs single-threaded. The parent waits with os.waitpid.

Each section's group is its own, so a hung one can be killed whole; which puts them outside the group whoever started test-all signals (build/worker.py kills test-all's whole group). So the parent turns SIGTERM and SIGHUP into an exception that kills every running group, and kills every section's group once all have finished, when no section can still be using an MSBuild node or compiler server another one started. Linux-only, as test-all is (its smokes need Xvfb).

Sections declare what they share: `needs`, the sections whose output they consume (a failed need fails the section unrun), and `holds`, named shared trees or budgets with a capacity each (HOLDS), which at most that many running sections hold at once. A section that writes a shared tree without holding it races silently; nothing can check that for it."""

import dataclasses
import os
import signal
import sys
import time
import traceback
from collections.abc import Callable, Collection, Mapping, Sequence

# The named resources sections hold, and how many running sections may hold each at once.
HOLDS: Mapping[str, int] = {
    # src/target and cargo's build dir: cargo takes its own lock on them anyway, so a second cargo section would only wait, taking a slot.
    "cargo": 1,
    # The .NET trees outside any publish lane: the Debug build the native cells and smokes read, and the libraries' shared obj/ (restore output, which every configuration shares), which a raw build restores into.
    "shared-tree": 1,
    # AOT publishes, the memory hogs (about 2.5 GB each at peak), so a small machine doesn't swap.
    "aot": 2,
}

# How many sections run at once.
SLOTS = 4

# A backstop against a hung section, which would otherwise stall the matrix (and CI) forever; the sections' own timeouts should fire first.
SECTION_TIMEOUT = 1800.0


@dataclasses.dataclass(frozen=True)
class Section:
    name: str
    run: Callable[[], bool]
    needs: tuple[str, ...] = ()
    holds: tuple[str, ...] = ()


@dataclasses.dataclass(frozen=True)
class Outcome:
    name: str
    passed: bool
    seconds: float


@dataclasses.dataclass(frozen=True)
class Report:
    # In declared order.
    outcomes: list[Outcome]
    # The machine's memory in use (MemTotal less MemAvailable) when the run started, and at its highest while it ran, in MiB: what the run cost the machine, for sizing SLOTS and the holds. Per-section figures would mislead, since a .NET build does its work in reused MSBuild nodes and compiler servers that aren't the section's own processes.
    memory_start_mib: float
    memory_peak_mib: float


def _chain_lengths(sections: Sequence[Section]) -> dict[str, int]:
    """Each section's longest chain of dependents, itself included: the sections that can't start until it finishes."""
    dependents: dict[str, list[str]] = {section.name: [] for section in sections}
    for section in sections:
        for need in section.needs:
            dependents[need].append(section.name)
    lengths: dict[str, int] = {}

    def length(name: str) -> int:
        if name not in lengths:
            lengths[name] = 1 + max((length(dependent) for dependent in dependents[name]), default=0)
        return lengths[name]

    for section in sections:
        length(section.name)
    return lengths


def validate(sections: Sequence[Section], holds: Mapping[str, int]) -> None:
    """Refuses a section list the scheduler can't run: duplicate names, a need on a section declared later (which also rules out cycles), or an undeclared hold."""
    seen: set[str] = set()
    for section in sections:
        if section.name in seen:
            raise ValueError(f"two sections are named {section.name}")
        for need in section.needs:
            if need not in seen:
                raise ValueError(f"{section.name} needs {need}, which isn't declared before it")
        for hold in section.holds:
            if hold not in holds:
                raise ValueError(f"{section.name} holds {hold}, which isn't one of {sorted(holds)}")
        seen.add(section.name)


@dataclasses.dataclass(frozen=True)
class Step:
    # Sections to start now, most urgent first.
    start: list[str]
    # Sections that can never run, because a need failed: each with the need that failed.
    unrunnable: list[tuple[str, str]]


def next_step(sections: Sequence[Section], finished: Mapping[str, bool], running: Collection[str], slots: int, holds: Mapping[str, int]) -> Step:
    """What the scheduler does next, given which sections have finished (and whether they passed) and which are running. Starts the sections with the longest chains of dependents first, in declared order among equals, as far as the free slots and the holds' capacities allow."""
    by_name = {section.name: section for section in sections}
    chains = _chain_lengths(sections)
    held = {hold: sum(1 for name in running for each in by_name[name].holds if each == hold) for hold in holds}
    unrunnable: list[tuple[str, str]] = []
    candidates: list[Section] = []
    for section in sections:
        if section.name in finished or section.name in running:
            continue
        failed = [need for need in section.needs if finished.get(need) is False]
        if failed:
            unrunnable.append((section.name, failed[0]))
        elif all(finished.get(need) for need in section.needs):
            candidates.append(section)
    order = {section.name: index for index, section in enumerate(sections)}
    candidates.sort(key=lambda section: (-chains[section.name], order[section.name]))
    start: list[str] = []
    free = slots - len(running)
    for section in candidates:
        if len(start) == free:
            break
        if all(held[hold] < holds[hold] for hold in section.holds):
            start.append(section.name)
            for hold in section.holds:
                held[hold] += 1
    return Step(start, unrunnable)


def printable(sections: Sequence[Section], finished: Collection[str], printed: int) -> int:
    """How many sections, in declared order, can have their logs printed: every one up to the first that hasn't finished. `printed` is how many already have been."""
    count = printed
    while count < len(sections) and sections[count].name in finished:
        count += 1
    return count


def _run_child(section: Section, log_path: str) -> None:
    """In the forked child: its own process group, so the parent can kill everything the section started; its output to the log; the section's verdict as the exit code. Never returns."""
    assert sys.platform != "win32", "run refuses Windows before forking"
    code = 1
    try:
        os.setpgid(0, 0)
        # The parent's handlers turn these into a cleanup the child has no part in.
        for signum in (signal.SIGTERM, signal.SIGHUP):
            signal.signal(signum, signal.SIG_DFL)
        # A background group reading the terminal would stop on SIGTTIN until the backstop killed it.
        null = os.open(os.devnull, os.O_RDONLY)
        os.dup2(null, 0)
        os.close(null)
        log = os.open(log_path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o644)
        os.dup2(log, 1)
        os.dup2(log, 2)
        os.close(log)
        # Python's own streams too, whatever the parent had them bound to; line-buffered, as tools run under -u, so a section's own lines stay in order with its commands' output.
        sys.stdout = open(1, "w", buffering=1, encoding="utf-8", errors="replace", closefd=False)
        sys.stderr = open(2, "w", buffering=1, encoding="utf-8", errors="replace", closefd=False)
        try:
            code = 0 if section.run() else 1
        except SystemExit as exit_:
            # util.run exits on a failed command, which has already printed why.
            code = 0 if exit_.code in (0, None) else 1
        except BaseException:
            traceback.print_exc()
            code = 1
    finally:
        sys.stdout.flush()
        sys.stderr.flush()
        os._exit(code)


def run(sections: Sequence[Section], log_dir: str, banner: Callable[[str], None]) -> Report:
    """Runs the sections concurrently (SLOTS at once, within HOLDS) and reports their outcomes in declared order. Prints a line as each starts and finishes, and each section's log whole, under its banner, once it and every section before it have finished."""
    # Inline rather than in a helper: pyright narrows on it, so the POSIX calls below type-check when it checks as Windows.
    if sys.platform == "win32":
        raise RuntimeError("test-all's sections run in forked children, which Windows doesn't have")
    validate(sections, HOLDS)
    by_name = {section.name: section for section in sections}
    finished: dict[str, bool] = {}
    outcomes: dict[str, Outcome] = {}
    # Each running section's child: pid, start time.
    running: dict[str, tuple[int, float]] = {}
    unrun_reasons: dict[str, str] = {}
    # Every group a section ran in, killed when the run ends.
    groups: list[int] = []
    # Sections killed by the backstop, which are killed once.
    killed: set[str] = set()
    printed = 0
    memory_start = _memory_in_use_mib()
    memory_peak = [memory_start]

    def log_path(name: str) -> str:
        return os.path.join(log_dir, f"{name}.log")

    def finish(name: str, passed: bool, seconds: float) -> None:
        finished[name] = passed
        outcomes[name] = Outcome(name, passed, seconds)
        print(f"-- finished {name}: {'PASS' if passed else 'FAIL'} in {seconds:.1f}s", flush=True)

    def print_ready() -> None:
        nonlocal printed
        ready = printable(sections, finished, printed)
        for section in sections[printed:ready]:
            banner(section.name)
            if section.name in unrun_reasons:
                print(f"FAIL: not run: {unrun_reasons[section.name]}")
            else:
                with open(log_path(section.name), encoding="utf-8", errors="replace") as log:
                    sys.stdout.write(log.read())
            sys.stdout.flush()
        printed = ready

    def terminated(signum: int, _frame: object) -> None:
        raise SystemExit(f"test-all: {signal.Signals(signum).name}")

    previous = {signum: signal.signal(signum, terminated) for signum in (signal.SIGTERM, signal.SIGHUP)}
    try:
        while len(finished) < len(sections):
            step = next_step(sections, finished, running, SLOTS, HOLDS)
            for name, need in step.unrunnable:
                unrun_reasons[name] = f"{need}, which it needs, failed"
                finish(name, False, 0.0)
            for name in step.start:
                print(f"-- started {name}", flush=True)
                # Anything buffered would be written again by the child.
                sys.stdout.flush()
                sys.stderr.flush()
                pid = os.fork()
                if pid == 0:
                    _run_child(by_name[name], log_path(name))
                # The child sets its group too; whichever runs first wins, and a kill can't reach the parent's group in between.
                os.setpgid(pid, pid)
                groups.append(pid)
                running[name] = (pid, time.monotonic())
            print_ready()
            if step.unrunnable:
                # Failing these may have made more unrunnable.
                continue
            if not running:
                raise RuntimeError(f"the section scheduler stalled with {sorted(set(by_name) - set(finished))} unfinished; a hold's capacity is too small for a section that holds it")
            _reap_one(running, finish, log_path, memory_peak, killed)
        print_ready()
    except BaseException:
        # Ctrl-C, SIGTERM or a bug in the scheduler: what has finished still prints, and the rest says where its log is.
        for section in sections[printed:]:
            if section.name in running:
                print(f"-- {section.name} was still running; its log so far: {log_path(section.name)}", flush=True)
        raise
    finally:
        # Nothing a section started outlives the run, finished or not.
        for group in groups:
            _kill_group(group)
        for signum, handler in previous.items():
            signal.signal(signum, handler)
    return Report([outcomes[section.name] for section in sections], memory_start, memory_peak[0])


# How often, in seconds, the parent says which sections are still running, so a long one isn't silence.
_PROGRESS_INTERVAL = 60.0


def _reap_one(running: dict[str, tuple[int, float]], finish: Callable[[str, bool, float], None], log_path: Callable[[str], str], memory_peak: list[float], killed: set[str]) -> None:
    """Waits for the next section's child to exit, or kills one that ran past SECTION_TIMEOUT, and records it; samples the machine's memory meanwhile. A child that exits on its own keeps its group until the run ends: an MSBuild node or compiler server it started may be serving another section's build by then."""
    assert sys.platform != "win32", "run refuses Windows before forking"
    last_progress = time.monotonic()
    while True:
        for name, (child, started) in running.items():
            pid, status = os.waitpid(child, os.WNOHANG)
            if pid != 0:
                del running[name]
                finish(name, os.waitstatus_to_exitcode(status) == 0, time.monotonic() - started)
                return
        memory_peak[0] = max(memory_peak[0], _memory_in_use_mib())
        now = time.monotonic()
        for name, (child, started) in running.items():
            if now - started > SECTION_TIMEOUT and name not in killed:
                killed.add(name)
                with open(log_path(name), "a", encoding="utf-8") as log:
                    log.write(f"\nFAIL: killed after {SECTION_TIMEOUT:.0f}s, the section backstop (lib/sections.py)\n")
                _kill_group(child)
        if now - last_progress > _PROGRESS_INTERVAL:
            last_progress = now
            print("-- still running: " + ", ".join(f"{name} ({now - started:.0f}s)" for name, (_, started) in running.items()), flush=True)
        time.sleep(0.2)


def _memory_in_use_mib() -> float:
    fields: dict[str, int] = {}
    with open("/proc/meminfo", encoding="ascii") as meminfo:
        for line in meminfo:
            key, value = line.split(":", 1)
            fields[key] = int(value.split()[0])
    # /proc/meminfo counts in KiB.
    return (fields["MemTotal"] - fields["MemAvailable"]) / 1024


def _kill_group(pid: int) -> None:
    assert sys.platform != "win32", "run refuses Windows before forking"
    try:
        os.killpg(pid, signal.SIGKILL)
    except ProcessLookupError:
        # The group is already gone: the usual case for a section that cleaned up after itself.
        pass
