"""Concurrent sections for test-all: each section runs as a child process of its own, contained with everything it starts (a process group on POSIX, a Job object on Windows), with its output going to a log of its own, and the parent prints the logs whole in the sections' declared order.

Processes rather than threads: every subprocess a section starts inherits its stdout, so threads' output would interleave, and a hung section can only be killed whole if it is a process tree of its own. A section is a command line (test-all re-executes itself to run one row; see its --child mode), so the scheduler is the same on every platform. The parent polls its children.

Each section's group or job is its own, so a hung one can be killed whole; which puts them outside the group whoever started test-all signals (build/worker.py kills test-all's whole group). So on POSIX the parent turns SIGTERM and SIGHUP into an exception that kills every running section, and on every platform it kills every section's group or job once all have finished, when no section can still be using an MSBuild node or compiler server another one started.

Sections declare what they share: `needs`, the sections whose output they consume (a failed need fails the section unrun), and `holds`, named shared trees or budgets with a capacity each (HOLDS), which at most that many running sections hold at once. A section that writes a shared tree without holding it races silently; nothing can check that for it."""

import ctypes
import dataclasses
import functools
import os
import signal
import subprocess
import sys
import time
from collections.abc import Callable, Collection, Mapping, Sequence
from contextlib import AbstractContextManager
from types import MappingProxyType
from typing import cast

from lib import util

# The named resources sections hold, and how many running sections may hold each at once.
HOLDS: Mapping[str, int] = {
    # src/target and cargo's build dir: cargo takes its own lock on them anyway, so a second cargo section would only wait, taking a slot.
    "cargo": 1,
    # The .NET trees outside any publish lane: the Debug build the native cells and smokes read, and the libraries' shared obj/ (restore output, which every configuration shares), which a raw build restores into.
    "shared-tree": 1,
    # AOT publishes, the memory hogs (about 2.5 GB each at peak), so a small machine doesn't swap.
    "aot": 2,
    # The session's own desktop, which a row showing a window on Windows or macOS uses (no display there is a test's own): one at a time, so no two windows fight over focus (matrix.Row.desktop).
    "desktop": 1,
    # A browser on Windows or macOS (matrix.holds_on): one at a time, since GitHub's 4-CPU Windows runner starves Firefoxes sharing it with each other and the publishes until their BiDi answers come later than the drivers wait, and its macOS runner has 3 CPUs.
    "browser": 1,
    # safaridriver, which serves one session per machine (lib/wasmbrowsersafari.py).
    "safari": 1,
    # The run's one iOS Simulator device (lib/simulator.py).
    "simulator": 1,
    # The run's one virtual Android device (lib/androidemulator.py), which is there only while a section holds it or will (Resources).
    "android": 1,
}

# How many sections run at once.
SLOTS = 4

# A backstop against a hung section, which would otherwise stall the matrix (and CI) forever; the sections' own timeouts should fire first.
SECTION_TIMEOUT = 1800.0


@dataclasses.dataclass(frozen=True)
class Section:
    name: str
    # The child's command line: its exit code is the verdict, 0 a pass.
    argv: tuple[str, ...]
    needs: tuple[str, ...] = ()
    holds: tuple[str, ...] = ()
    # Set in the child's environment on top of the parent's.
    env: Mapping[str, str] = dataclasses.field(default_factory=lambda: MappingProxyType({}))


@dataclasses.dataclass
class Wait:
    """How long a section waited between its needs passing and its start, by what held it back: a free slot, or (when one of its holds was at capacity) that hold. A hold wins over a slot, since more slots wouldn't have started it."""
    slot: float = 0.0
    holds: dict[str, float] = dataclasses.field(default_factory=lambda: {})


@dataclasses.dataclass
class Schedule:
    """When a section's needs had all passed and when it started (time.monotonic()), and what it waited on in between."""
    ready_at: float
    # None while it waits.
    started_at: float | None = None
    wait: Wait = dataclasses.field(default_factory=Wait)


@dataclasses.dataclass(frozen=True)
class Outcome:
    name: str
    passed: bool
    seconds: float
    # None for a section that never ran, because a need failed.
    schedule: Schedule | None


@dataclasses.dataclass
class Report:
    """What a run found, filled in as it goes, so a run cut short still has what finished and what was ready to run or running then (scheduled)."""
    # As each section finishes.
    outcomes: dict[str, Outcome] = dataclasses.field(default_factory=lambda: {})
    # The sections ready to run, waiting or running, that haven't finished.
    scheduled: dict[str, Schedule] = dataclasses.field(default_factory=lambda: {})
    # The machine's memory in use (MemTotal less MemAvailable) when the run started, and at its highest while it ran, in MiB: what the run cost the machine, for sizing SLOTS and the holds. Per-section figures would mislead, since a .NET build does its work in reused MSBuild nodes and compiler servers that aren't the section's own processes. None until the run starts.
    memory_start_mib: float | None = None
    memory_peak_mib: float | None = None
    # The sections the backstop killed, which may have died mid-write.
    killed: set[str] = dataclasses.field(default_factory=lambda: set())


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
    # Sections whose needs have passed but that can't start yet: each with the first of its holds at capacity, or None when only a free slot is missing.
    blocked: dict[str, str | None]


def next_step(sections: Sequence[Section], finished: Mapping[str, bool], running: Collection[str], slots: int, holds: Mapping[str, int]) -> Step:
    """What the scheduler does next, given which sections have finished (and whether they passed) and which are running. Starts the sections with the longest chains of dependents first, in declared order among equals, as far as the free slots and the holds' capacities allow, and says what holds back the rest."""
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
    blocked: dict[str, str | None] = {}
    free = slots - len(running)
    for section in candidates:
        full = next((hold for hold in section.holds if held[hold] >= holds[hold]), None)
        if full is not None or len(start) == free:
            blocked[section.name] = full
            continue
        start.append(section.name)
        for hold in section.holds:
            held[hold] += 1
    return Step(start, unrunnable, blocked)


def printable(sections: Sequence[Section], finished: Collection[str], printed: int) -> int:
    """How many sections, in declared order, can have their logs printed: every one up to the first that hasn't finished. `printed` is how many already have been."""
    count = printed
    while count < len(sections) and sections[count].name in finished:
        count += 1
    return count


class _Child:
    """One section's child process and everything it starts: a session (and so a process group) of its own on POSIX, a Job object on Windows, either of which kill() ends whole."""

    def __init__(self, argv: Sequence[str], log_path: str, extra_env: Mapping[str, str]) -> None:
        # Children write their logs as UTF-8 whatever the locale (Windows redirects stdout in its code page otherwise, which can't encode a test's output).
        env = dict(os.environ, PYTHONIOENCODING="utf-8", **extra_env)
        with open(log_path, "wb") as log:
            if sys.platform == "win32":
                self._job = _win_job()
                # Suspended until it is in its job, so nothing it starts escapes the job.
                self._process = subprocess.Popen(argv, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT, env=env, creationflags=subprocess.CREATE_NEW_PROCESS_GROUP | _CREATE_SUSPENDED)
                _win_contain(self._job, self._process)
            else:
                self._process = subprocess.Popen(argv, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT, env=env, start_new_session=True)

    def poll(self) -> int | None:
        return self._process.poll()

    def kill(self) -> None:
        if sys.platform == "win32":
            _win_terminate(self._job)
        else:
            try:
                os.killpg(self._process.pid, signal.SIGKILL)
            except ProcessLookupError:
                # The group is already gone: the usual case for a section that cleaned up after itself.
                pass

    def release(self) -> None:
        """Kills what's left of the child's tree and frees what holds it, at the end of the run."""
        self.kill()
        self._process.wait()
        if sys.platform == "win32":
            _win_close(self._job)


# What a hold stands for that exists only while sections need it, such as a virtual device and its memory, by hold: opened before the first section holding it starts, and closed once the last has finished.
Resources = Mapping[str, Callable[[], AbstractContextManager[None]]]


def run(sections: Sequence[Section], log_dir: str, banner: Callable[[str], None], report: Report, resources: Resources = MappingProxyType({})) -> None:
    """Runs the sections concurrently (SLOTS at once, within HOLDS), filling in `report` as they finish. A section whose resource can't be opened (a RuntimeError) fails unrun, with the reason. Prints a line as each starts and finishes, and each section's log whole, under its banner, once it and every section before it have finished."""
    validate(sections, HOLDS)
    by_name = {section.name: section for section in sections}
    finished: dict[str, bool] = {}
    # Each running section's child, and when it started.
    running: dict[str, tuple[_Child, float]] = {}
    unrun_reasons: dict[str, str] = {}
    # Every child a section ran as, released when the run ends.
    children: list[_Child] = []
    # What held each waiting section back at the last step, charged to it when the next one comes.
    blocked: dict[str, str | None] = {}
    last_step = time.monotonic()
    printed = 0
    report.memory_start_mib = _memory_in_use_mib()
    report.memory_peak_mib = report.memory_start_mib

    def log_path(name: str) -> str:
        return os.path.join(log_dir, f"{name}.log")

    def finish(name: str, passed: bool, seconds: float) -> None:
        finished[name] = passed
        report.outcomes[name] = Outcome(name, passed, seconds, report.scheduled.pop(name, None))
        print(f"-- finished {name}: {'PASS' if passed else 'FAIL'} in {seconds:.1f}s", flush=True)

    opened: dict[str, AbstractContextManager[None]] = {}

    def open_resources(section: Section) -> None:
        for hold in section.holds:
            if hold in resources and hold not in opened:
                resource = resources[hold]()
                resource.__enter__()
                opened[hold] = resource

    def close_resources(wanted: Collection[str]) -> None:
        for hold in [hold for hold in opened if hold not in wanted]:
            opened.pop(hold).__exit__(None, None, None)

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

    previous = _install_termination_handlers()
    try:
        while len(finished) < len(sections):
            step = next_step(sections, finished, running, SLOTS, HOLDS)
            # Nothing changes what holds a section back between steps, so the time since the last one goes to what held each back then.
            now = time.monotonic()
            for name, hold in blocked.items():
                wait = report.scheduled[name].wait
                if hold is None:
                    wait.slot += now - last_step
                else:
                    wait.holds[hold] = wait.holds.get(hold, 0.0) + now - last_step
            last_step = now
            blocked = step.blocked
            for name in [*step.start, *step.blocked]:
                report.scheduled.setdefault(name, Schedule(ready_at=now))
            for name, need in step.unrunnable:
                unrun_reasons[name] = f"{need}, which it needs, failed"
                finish(name, False, 0.0)
            unopened = False
            for name in step.start:
                try:
                    open_resources(by_name[name])
                except RuntimeError as error:
                    unopened = True
                    unrun_reasons[name] = str(error)
                    finish(name, False, 0.0)
                    continue
                print(f"-- started {name}", flush=True)
                child = _Child(by_name[name].argv, log_path(name), by_name[name].env)
                children.append(child)
                running[name] = (child, now)
                report.scheduled[name].started_at = now
            print_ready()
            if step.unrunnable or unopened:
                # Failing these may have made more unrunnable.
                continue
            if not running:
                raise RuntimeError(f"the section scheduler stalled with {sorted(set(by_name) - set(finished))} unfinished; a hold's capacity is too small for a section that holds it")
            _reap_one(running, finish, log_path, report)
            close_resources({hold for section in sections if section.name not in finished for hold in section.holds})
        print_ready()
    except BaseException:
        # Ctrl-C, SIGTERM or a bug in the scheduler: what has finished still prints, and the rest says where its log is.
        for section in sections[printed:]:
            if section.name in running:
                print(f"-- {section.name} was still running; its log so far: {log_path(section.name)}", flush=True)
        raise
    finally:
        # Nothing a section started outlives the run, finished or not.
        for child in children:
            child.release()
        close_resources(())
        _restore_termination_handlers(previous)


# How often, in seconds, the parent says which sections are still running, so a long one isn't silence.
_PROGRESS_INTERVAL = 60.0


def _reap_one(running: dict[str, tuple[_Child, float]], finish: Callable[[str, bool, float], None], log_path: Callable[[str], str], report: Report) -> None:
    """Waits for the next section's child to exit, or kills one that ran past SECTION_TIMEOUT, and records it; samples the machine's memory meanwhile. A child that exits on its own keeps its group or job until the run ends: an MSBuild node or compiler server it started may be serving another section's build by then."""
    last_progress = time.monotonic()
    while True:
        for name, (child, started) in running.items():
            code = child.poll()
            if code is not None:
                del running[name]
                finish(name, code == 0, time.monotonic() - started)
                return
        report.memory_peak_mib = max(report.memory_peak_mib or 0.0, _memory_in_use_mib())
        now = time.monotonic()
        for name, (child, started) in running.items():
            if now - started > SECTION_TIMEOUT and name not in report.killed:
                report.killed.add(name)
                with open(log_path(name), "a", encoding="utf-8") as log:
                    log.write(f"\nFAIL: killed after {SECTION_TIMEOUT:.0f}s, the section backstop (lib/sections.py)\n")
                child.kill()
        if now - last_progress > _PROGRESS_INTERVAL:
            last_progress = now
            print("-- still running: " + ", ".join(f"{name} ({now - started:.0f}s)" for name, (_, started) in running.items()), flush=True)
        time.sleep(0.2)


def _install_termination_handlers() -> dict[int, object]:
    """On POSIX, SIGTERM and SIGHUP become an exception, so the run's cleanup kills every section's group; Windows has neither, and Ctrl-C is already one."""
    if sys.platform == "win32":
        return {}

    def terminated(signum: int, _frame: object) -> None:
        raise util.Terminated(f"test-all: {signal.Signals(signum).name}")

    return {signum: signal.signal(signum, terminated) for signum in (signal.SIGTERM, signal.SIGHUP)}


def _restore_termination_handlers(previous: Mapping[int, object]) -> None:
    for signum, handler in previous.items():
        signal.signal(signum, cast(signal.Handlers, handler))


def _memory_in_use_mib() -> float:
    """The machine's memory in use, in MiB: MemTotal less MemAvailable on Linux, the same pair from GlobalMemoryStatusEx on Windows, and on macOS its memory less the free and file-cache pages (_memory_mib)."""
    total, available = _memory_mib()
    return total - available


def memory_total_mib() -> float:
    """The machine's memory, in MiB."""
    return _memory_mib()[0]


def _memory_mib() -> tuple[float, float]:
    """The machine's total and available memory, in MiB."""
    if sys.platform == "win32":
        status = _MemoryStatusEx()
        status.dwLength = ctypes.sizeof(status)
        if not ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
            raise ctypes.WinError()
        return status.ullTotalPhys / 2**20, status.ullAvailPhys / 2**20
    if sys.platform == "darwin":
        # Through sysctl rather than vm_stat, since the scheduler samples this five times a second. Available is the free pages and the file cache's, which the kernel reclaims first: an approximation of Linux's MemAvailable, which macOS keeps no figure for.
        page = _sysctl_uint64("hw.pagesize")
        return _sysctl_uint64("hw.memsize") / 2**20, (_sysctl_uint64("vm.page_free_count") + _sysctl_uint64("vm.page_pageable_external_count")) * page / 2**20
    fields: dict[str, int] = {}
    with open("/proc/meminfo", encoding="ascii") as meminfo:
        for line in meminfo:
            key, value = line.split(":", 1)
            fields[key] = int(value.split()[0])
    # /proc/meminfo counts in KiB.
    return fields["MemTotal"] / 1024, fields["MemAvailable"] / 1024


@functools.cache
def _libc() -> ctypes.CDLL:
    return ctypes.CDLL(None, use_errno=True)


def _sysctl_uint64(name: str) -> int:
    """A numeric sysctl on macOS, whatever its width (some are 32-bit, some 64)."""
    value = ctypes.c_uint64(0)
    size = ctypes.c_size_t(ctypes.sizeof(value))
    if _libc().sysctlbyname(name.encode(), ctypes.byref(value), ctypes.byref(size), None, ctypes.c_size_t(0)) != 0:
        raise OSError(ctypes.get_errno(), f"sysctl {name} failed")
    # Little-endian, so a 32-bit value fills the low half of the zeroed 64.
    return value.value


# --- Windows: Job objects, through ctypes (the stdlib has no binding).

_CREATE_SUSPENDED = 0x00000004
_JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000
_JOB_OBJECT_EXTENDED_LIMIT_INFORMATION = 9


class _MemoryStatusEx(ctypes.Structure):
    _fields_ = [("dwLength", ctypes.c_uint32), ("dwMemoryLoad", ctypes.c_uint32), ("ullTotalPhys", ctypes.c_uint64), ("ullAvailPhys", ctypes.c_uint64), ("ullTotalPageFile", ctypes.c_uint64), ("ullAvailPageFile", ctypes.c_uint64), ("ullTotalVirtual", ctypes.c_uint64), ("ullAvailVirtual", ctypes.c_uint64), ("ullAvailExtendedVirtual", ctypes.c_uint64)]


class _IoCounters(ctypes.Structure):
    _fields_ = [(name, ctypes.c_uint64) for name in ("ReadOperationCount", "WriteOperationCount", "OtherOperationCount", "ReadTransferCount", "WriteTransferCount", "OtherTransferCount")]


class _BasicLimits(ctypes.Structure):
    _fields_ = [("PerProcessUserTimeLimit", ctypes.c_int64), ("PerJobUserTimeLimit", ctypes.c_int64), ("LimitFlags", ctypes.c_uint32), ("MinimumWorkingSetSize", ctypes.c_size_t), ("MaximumWorkingSetSize", ctypes.c_size_t), ("ActiveProcessLimit", ctypes.c_uint32), ("Affinity", ctypes.c_size_t), ("PriorityClass", ctypes.c_uint32), ("SchedulingClass", ctypes.c_uint32)]


class _ExtendedLimits(ctypes.Structure):
    _fields_ = [("BasicLimitInformation", _BasicLimits), ("IoInfo", _IoCounters), ("ProcessMemoryLimit", ctypes.c_size_t), ("JobMemoryLimit", ctypes.c_size_t), ("PeakProcessMemoryUsed", ctypes.c_size_t), ("PeakJobMemoryUsed", ctypes.c_size_t)]


def _win_job() -> int:
    """A Job object that kills its processes when its last handle closes, so a crashed parent leaves nothing behind."""
    if sys.platform != "win32":
        raise RuntimeError("Job objects are Windows-only")
    kernel32 = ctypes.windll.kernel32
    kernel32.CreateJobObjectW.restype = ctypes.c_void_p
    job = kernel32.CreateJobObjectW(None, None)
    if not job:
        raise ctypes.WinError()
    limits = _ExtendedLimits()
    limits.BasicLimitInformation.LimitFlags = _JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    if not kernel32.SetInformationJobObject(ctypes.c_void_p(job), _JOB_OBJECT_EXTENDED_LIMIT_INFORMATION, ctypes.byref(limits), ctypes.sizeof(limits)):
        raise ctypes.WinError()
    return job


def _win_contain(job: int, process: "subprocess.Popen[bytes]") -> None:
    """Puts the suspended child in its job, then lets it run."""
    if sys.platform != "win32":
        raise RuntimeError("Job objects are Windows-only")
    handle = ctypes.c_void_p(int(process._handle))  # pyright: ignore[reportAttributeAccessIssue, reportUnknownMemberType, reportUnknownArgumentType]
    if not ctypes.windll.kernel32.AssignProcessToJobObject(ctypes.c_void_p(job), handle):
        process.kill()
        raise ctypes.WinError()
    # NtResumeProcess resumes every thread of the process; Popen keeps no handle to the main thread for ResumeThread.
    if ctypes.windll.ntdll.NtResumeProcess(handle) != 0:
        process.kill()
        raise RuntimeError(f"NtResumeProcess failed for section child {process.pid}")


def _win_terminate(job: int) -> None:
    if sys.platform != "win32":
        raise RuntimeError("Job objects are Windows-only")
    if not ctypes.windll.kernel32.TerminateJobObject(ctypes.c_void_p(job), 1):
        raise ctypes.WinError()


def _win_close(job: int) -> None:
    if sys.platform != "win32":
        raise RuntimeError("Job objects are Windows-only")
    ctypes.windll.kernel32.CloseHandle(ctypes.c_void_p(job))
