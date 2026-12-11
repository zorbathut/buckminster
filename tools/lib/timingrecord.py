"""test-all's per-run timing record, kept in the main checkout's history, and the closing summary printed from it. The format, where records live and how to compare them: ARCHITECTURE.md "Where test-all's time goes"."""

import dataclasses
import json
import os
import time
from collections.abc import Mapping, Sequence
from typing import cast

from lib import sections
from lib import timing

# The history: one record per run, in the main checkout, so every worktree's runs land in one place.
HISTORY_DIR = ".timings"
RECORD_FORMAT = 1

# What became of a run, and of each row in it: closed vocabularies, which only grow.
OUTCOMES = ("passed", "failed", "build-failed", "killed", "interrupted", "error")
VERDICTS = ("pass", "fail", "unrunnable", "killed", "interrupted", "waiting", "unstarted")

# The run's own spans that the summary treats specially: the build, whose scons targets it lists; the matrix, which the rows' lines stand for; and the check after every row that the tree's outputs lie where recovery reaches them, whose ok is that check's verdict.
BUILD_SPAN = "build"
MATRIX_SPAN = "matrix"
COVERED_SPAN = "build-outputs-covered"


@dataclasses.dataclass(frozen=True)
class RunFacts:
    """What a record says about its run besides the times."""
    started_utc: str
    commit: str | None
    dirty: bool | None
    worktree: str
    argv: list[str]
    # The selected rows in declared order, and those of them this platform can't run, with why.
    rows: list[str]
    not_run: Mapping[str, str]
    complete: bool
    host: Mapping[str, object]
    outcome: str
    # None when the run stopped before the matrix, which measures them.
    memory_start_mib: float | None
    memory_peak_mib: float | None


def history_path(main_checkout: str, worktree: str, started: float, nonce: str) -> str:
    """Where a run's record goes in the history: named by its UTC start, the worktree it ran in and a nonce, so concurrent runs never collide and a listing sorts by when runs began."""
    return os.path.join(main_checkout, HISTORY_DIR, f"{time.strftime('%Y%m%dT%H%M%SZ', time.gmtime(started))}-{worktree}-{nonce}.json")


def write_record(path: str, record: Mapping[str, object]) -> None:
    """Writes a record whole or not at all: to a temporary name beside it, then renamed into place. Deliberately no fsync, unlike buildguard's durable writes: a record lost to a crash costs a timing, never a tree."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    partial = path + ".partial"
    with open(partial, "w", encoding="utf-8", newline="\n") as handle:
        json.dump(record, handle, indent=1, sort_keys=True)
        handle.write("\n")
    os.replace(partial, path)


def _seconds(value: float) -> float:
    return round(value, 3)


def row_entry(name: str, report: sections.Report, sink: str, anchor: float, now: float) -> dict[str, object]:
    """A row's part of the record: its verdict, when it was ready and started (offsets from `anchor`), what it waited on, how long it ran, and its phases from its sink (offsets from its start). When the run stopped early, a row then running is `interrupted`, with the seconds it had run, one ready but held back is `waiting`, and one whose needs hadn't passed is `unstarted`."""
    entry: dict[str, object] = {"name": name}
    if name in report.outcomes:
        outcome = report.outcomes[name]
        schedule = outcome.schedule
        if name in report.killed:
            entry["verdict"] = "killed"
        elif schedule is None:
            entry["verdict"] = "unrunnable"
        else:
            entry["verdict"] = "pass" if outcome.passed else "fail"
        seconds = outcome.seconds
    elif name in report.scheduled:
        schedule = report.scheduled[name]
        entry["verdict"] = "waiting" if schedule.started_at is None else "interrupted"
        seconds = None if schedule.started_at is None else now - schedule.started_at
    else:
        schedule = None
        entry["verdict"] = "unstarted"
        seconds = None
    if schedule is not None:
        entry["ready"] = _seconds(schedule.ready_at - anchor)
        entry["wait"] = {"slot": _seconds(schedule.wait.slot), "holds": {hold: _seconds(held) for hold, held in sorted(schedule.wait.holds.items())}}
        if schedule.started_at is not None and seconds is not None:
            entry["start"] = _seconds(schedule.started_at - anchor)
            entry["seconds"] = _seconds(seconds)
            entry["phases"] = timing.read_spans(sink, schedule.started_at)
    return entry


def run_record(facts: RunFacts, spans: list[dict[str, object]], rows: list[dict[str, object]]) -> dict[str, object]:
    """The record, refusing what its readers would: an outcome or verdict outside the vocabularies."""
    if facts.outcome not in OUTCOMES:
        raise ValueError(f"a run's outcome must be one of {OUTCOMES}, not {facts.outcome!r}")
    for row in rows:
        if row["verdict"] not in VERDICTS:
            raise ValueError(f"row {row['name']}'s verdict must be one of {VERDICTS}, not {row['verdict']!r}")
    return {
        "format": RECORD_FORMAT,
        "started_utc": facts.started_utc,
        "commit": facts.commit,
        "dirty": facts.dirty,
        "worktree": facts.worktree,
        "argv": facts.argv,
        "selection": {"complete": facts.complete, "rows": facts.rows, "not_run": dict(sorted(facts.not_run.items()))},
        "host": dict(facts.host),
        "outcome": facts.outcome,
        "memory_mib": {"start": None if facts.memory_start_mib is None else round(facts.memory_start_mib), "peak": None if facts.memory_peak_mib is None else round(facts.memory_peak_mib)},
        "spans": spans,
        "rows": rows,
    }


def _span_lines(spans: Sequence[Mapping[str, object]], indent: int) -> list[str]:
    """Each span as an indented line of its name and seconds, nested by depth; a span that never ended says so."""
    lines: list[str] = []
    for each in spans:
        name = "  " * (indent + cast(int, each["depth"])) + str(each["name"])
        seconds = each["seconds"]
        # The seconds line up with the rows', past their verdict; a name longer than the rows' column runs into the verdict's.
        lines.append(f"{name:45s} {'unfinished' if seconds is None else f'{cast(float, seconds):7.1f}s'}{'' if each['ok'] is not False else '  (failed)'}")
    return lines


def summary_lines(record: Mapping[str, object]) -> list[str]:
    """test-all's closing summary, from the record: the run's phases, the build's targets nested in it with what no target accounts for, each selected row's verdict, time, wait and phases, and the coverage check's verdict. Only the rows' and the check's own lines carry PASS or FAIL, which other tools count."""
    spans = cast(list[dict[str, object]], record["spans"])
    lines: list[str] = []
    for each in spans:
        if each["depth"] != 0 or each["name"] in (MATRIX_SPAN, COVERED_SPAN):
            continue
        lines += _span_lines([each], 0)
        if each["name"] == BUILD_SPAN and each["seconds"] is not None:
            began = cast(float, each["start"])
            ended = began + cast(float, each["seconds"])
            targets = [inner for inner in spans if inner["depth"] == 1 and began <= cast(float, inner["start"]) < ended]
            lines += _span_lines(targets, 0)
            attributed = sum(cast(float, target["seconds"] or 0.0) for target in targets)
            lines.append(f"{'  (unattributed)':45s} {cast(float, each['seconds']) - attributed:7.1f}s")
    selection = cast(dict[str, object], record["selection"])
    not_run = cast(dict[str, str], selection["not_run"])
    rows = {cast(str, row["name"]): row for row in cast(list[dict[str, object]], record["rows"])}
    for name in cast(list[str], selection["rows"]):
        if name in not_run:
            lines.append(f"{name:40s} NOT RUN  {not_run[name]}")
            continue
        row = rows[name]
        mark = "PASS" if row["verdict"] == "pass" else "FAIL"
        if "seconds" not in row:
            lines.append(f"{name:40s} {mark} {0.0:7.1f}s")
            continue
        wait = cast(dict[str, object], row["wait"])
        holds = cast(dict[str, float], wait["holds"])
        waited = cast(float, wait["slot"]) + sum(holds.values())
        note = ""
        if waited >= 0.05:
            parts = ([f"slot {cast(float, wait['slot']):.1f}s"] if cast(float, wait["slot"]) >= 0.05 else []) + [f"{hold} {seconds:.1f}s" for hold, seconds in holds.items() if seconds >= 0.05]
            note = f"  waited {waited:.1f}s ({', '.join(parts)})"
        lines.append(f"{name:40s} {mark} {cast(float, row['seconds']):7.1f}s{note}")
        lines += _span_lines(cast(list[dict[str, object]], row["phases"]), 1)
    for each in spans:
        if each["name"] == COVERED_SPAN and each["seconds"] is not None:
            lines.append(f"{COVERED_SPAN:40s} {'PASS' if each['ok'] else 'FAIL'} {cast(float, each['seconds']):7.1f}s")
    return lines
