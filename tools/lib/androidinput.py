"""Input from hardware an Android device hasn't got, a keyboard, a mouse or a touchscreen of our own, made with Android's own `uinput` tool: what an app then gets has gone the way real hardware's does, scan codes and all, which `input keyevent` skips. One at a time, each gone again when its input is through, since Android cancels what one device is doing when another starts."""

import json
from collections.abc import Sequence

from lib import androidemulator

# How long Android takes to notice a new device, in milliseconds, and then an app to see one thing before the next.
_REGISTERED = 2500
_BETWEEN = 100
_SCRIPT = "/data/local/tmp/buckminster-input"
_TOUCH_SLOTS = 10

# One report: what changed at once, each as type, code and value, by the names Linux gives them (linux/input-event-codes.h).
Report = Sequence[tuple[str, str, int]]


def keyboard(device: androidemulator.Device, key: str) -> None:
    """Presses `key` (KEY_A) and lets it go in the same moment, or Android, slow on a new keyboard's first key, would repeat it."""
    # Every letter, or Android doesn't take it for a keyboard.
    letters = [f"KEY_{letter}" for letter in "ABCDEFGHIJKLMNOPQRSTUVWXYZ"]
    _run(device, [("UI_SET_EVBIT", ["EV_KEY"]), ("UI_SET_KEYBIT", sorted({*letters, key}))], [], [[("EV_KEY", key, 1)], [("EV_KEY", key, 0)]], 0)


def mouse(device: androidemulator.Device, reports: Sequence[Report]) -> None:
    """Moves (REL_X, REL_Y), presses (BTN_LEFT, BTN_RIGHT, BTN_MIDDLE) and rolls (REL_WHEEL) a mouse."""
    _run(device, [("UI_SET_EVBIT", ["EV_KEY", "EV_REL"]), ("UI_SET_KEYBIT", ["BTN_LEFT", "BTN_RIGHT", "BTN_MIDDLE"]), ("UI_SET_RELBIT", ["REL_X", "REL_Y", "REL_WHEEL"])], [], reports, _BETWEEN)


def two_fingers(device: androidemulator.Device, first: tuple[int, int], second: tuple[int, int]) -> None:
    """Puts two fingers down on the upright screen, one after the other, and lifts them in that order."""
    maximums = {"ABS_MT_SLOT": _TOUCH_SLOTS - 1, "ABS_MT_TRACKING_ID": 65535, "ABS_MT_POSITION_X": androidemulator.SCREEN[0] - 1, "ABS_MT_POSITION_Y": androidemulator.SCREEN[1] - 1}

    def finger(slot: int, at: tuple[int, int] | None) -> list[tuple[str, str, int]]:
        report = [("EV_ABS", "ABS_MT_SLOT", slot), ("EV_ABS", "ABS_MT_TRACKING_ID", -1 if at is None else slot + 1)]
        return report if at is None else [*report, ("EV_ABS", "ABS_MT_POSITION_X", at[0]), ("EV_ABS", "ABS_MT_POSITION_Y", at[1])]

    bits = [("UI_SET_EVBIT", ["EV_KEY", "EV_ABS"]), ("UI_SET_KEYBIT", ["BTN_TOUCH"]), ("UI_SET_ABSBIT", list(maximums)), ("UI_SET_PROPBIT", ["INPUT_PROP_DIRECT"])]
    ranges: list[dict[str, object]] = [{"code": code, "info": {"value": 0, "minimum": 0, "maximum": maximum, "fuzz": 0, "flat": 0, "resolution": 0}} for code, maximum in maximums.items()]
    _run(device, bits, ranges, [[*finger(0, first), ("EV_KEY", "BTN_TOUCH", 1)], finger(1, second), finger(0, None), [*finger(1, None), ("EV_KEY", "BTN_TOUCH", 0)]], _BETWEEN)


def _run(device: androidemulator.Device, bits: Sequence[tuple[str, list[str]]], ranges: list[dict[str, object]], reports: Sequence[Report], between: int) -> None:
    commands: list[dict[str, object]] = [{"id": 1, "command": "register", "name": "Buckminster test input", "vid": 1, "pid": 1, "bus": "usb", "configuration": [{"type": kind, "data": data} for kind, data in bits], **({"abs_info": ranges} if ranges else {})}]
    commands.append({"id": 1, "command": "delay", "duration": _REGISTERED})
    for report in reports:
        commands.append({"id": 1, "command": "inject", "events": [part for change in [*report, ("EV_SYN", "SYN_REPORT", 0)] for part in change]})
        if between:
            commands.append({"id": 1, "command": "delay", "duration": between})
    # It stays until the last report is through.
    commands.append({"id": 1, "command": "delay", "duration": _BETWEEN})
    text = "\n".join(json.dumps(command) for command in commands)
    # Quoted, so the shell leaves the text alone.
    device.shell(f"cat > {_SCRIPT} <<'EOF'\n{text}\nEOF\nuinput {_SCRIPT}")
