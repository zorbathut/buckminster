"""The smokes' input vocabulary: what a step does to the window under test, as values, so each input driver is a backend that says it its own way (xdotool_args for X). A key is named by its W3C UI Events code, the engine's KeyCode vocabulary, so a step reads as the key the demo logs. Pinned by smokeinput_test.py."""

import enum
from dataclasses import dataclass


class Motion(enum.Enum):
    # Down, then up.
    TAP = "tap"
    DOWN = "down"
    UP = "up"


@dataclass(frozen=True)
class Key:
    code: str
    motion: Motion


@dataclass(frozen=True)
class Burst:
    """Actions sent at once, with nothing awaited between them: a key held across awaited steps would auto-repeat, and a key pressed with the focus change must race the host's handling of it."""
    actions: tuple["Action", ...]


@dataclass(frozen=True)
class MouseMove:
    """To (x, y) in the window's device pixels, from its client area's corner."""
    x: int
    y: int


@dataclass(frozen=True)
class MouseLeave:
    """Out of the window, to a point the backend knows is clear of it."""


class Button(enum.Enum):
    LEFT = "left"
    MIDDLE = "middle"
    RIGHT = "right"
    BACK = "back"
    FORWARD = "forward"


@dataclass(frozen=True)
class MouseButton:
    """At wherever the mouse is."""
    button: Button
    motion: Motion


@dataclass(frozen=True)
class Wheel:
    """One notch at wherever the mouse is, as the demo logs it: (0, 1) up, (0, -1) down, (-1, 0) left, (1, 0) right."""
    x: int
    y: int

    def __post_init__(self) -> None:
        if (self.x, self.y) not in ((0, 1), (0, -1), (-1, 0), (1, 0)):
            raise ValueError(f"a wheel step is one notch along one axis, not ({self.x}, {self.y})")


@dataclass(frozen=True)
class WindowFocus:
    pass


@dataclass(frozen=True)
class WindowUnfocus:
    """Focus away from the window, to the desktop's root."""


@dataclass(frozen=True)
class WindowResize:
    """The window's client area to width x height device pixels."""
    width: int
    height: int


Action = Key | Burst | MouseMove | MouseLeave | MouseButton | Wheel | WindowFocus | WindowUnfocus | WindowResize


@dataclass(frozen=True)
class XdotoolTarget:
    """What xdotool needs beyond an action: the X window under test, the screen point a MouseLeave goes to (None for a target the mouse never leaves), and, for a window whose client area isn't an X window of its own (a browser's canvas), the screen point of that area's corner, which moves are made relative to; None moves relative to `wid`."""
    wid: str
    leave: tuple[int, int] | None
    origin: tuple[int, int] | None


# The keysyms of codes that aren't a letter or a function key, which map by rule.
_XDOTOOL_KEYSYMS = {
    "ShiftLeft": "Shift_L",
    "ShiftRight": "Shift_R",
    "ControlLeft": "Control_L",
    "AltLeft": "Alt_L",
    "MetaLeft": "Super_L",
    "Escape": "Escape",
    "Backspace": "BackSpace",
    "Tab": "Tab",
}
_XDOTOOL_KEY_COMMANDS = {Motion.TAP: "key", Motion.DOWN: "keydown", Motion.UP: "keyup"}
_XDOTOOL_BUTTON_COMMANDS = {Motion.TAP: "click", Motion.DOWN: "mousedown", Motion.UP: "mouseup"}
# X's pointer buttons: the wheel is buttons 4 to 7 (up, down, left, right).
_XDOTOOL_BUTTONS = {Button.LEFT: 1, Button.MIDDLE: 2, Button.RIGHT: 3, Button.BACK: 8, Button.FORWARD: 9}
_XDOTOOL_WHEEL = {(0, 1): 4, (0, -1): 5, (-1, 0): 6, (1, 0): 7}


def xdotool_keysym(code: str) -> str:
    """The X keysym xdotool types for a W3C key code; raises ValueError for a code the smokes have no keysym for."""
    if len(code) == 4 and code.startswith("Key") and code[3].isupper():
        return code[3].lower()
    if code[:1] == "F" and code[1:].isdigit():
        return code
    if code in _XDOTOOL_KEYSYMS:
        return _XDOTOOL_KEYSYMS[code]
    raise ValueError(f"no xdotool keysym for the key code {code!r}")


def xdotool_args(action: Action, target: XdotoolTarget) -> list[str]:
    """xdotool's argv tail for `action`. Keys and buttons go through XTEST to the focused window and the pointer, never `--window`, which falls back to XSendEvent: synthetic events whose modifier state xdotool makes up. A burst's actions chain in one invocation."""
    match action:
        case Key(code, motion):
            return [_XDOTOOL_KEY_COMMANDS[motion], xdotool_keysym(code)]
        case Burst(actions):
            return [arg for action in actions for arg in xdotool_args(action, target)]
        case MouseMove(x, y):
            if target.origin is None:
                return ["mousemove", "--window", target.wid, str(x), str(y)]
            return ["mousemove", str(target.origin[0] + x), str(target.origin[1] + y)]
        case MouseLeave():
            if target.leave is None:
                raise ValueError(f"no point for the mouse to leave X window {target.wid} to")
            return ["mousemove", str(target.leave[0]), str(target.leave[1])]
        case MouseButton(button, motion):
            return [_XDOTOOL_BUTTON_COMMANDS[motion], str(_XDOTOOL_BUTTONS[button])]
        case Wheel(x, y):
            return ["click", str(_XDOTOOL_WHEEL[(x, y)])]
        case WindowFocus():
            return ["windowfocus", "--sync", target.wid]
        case WindowUnfocus():
            # The root window: the one search finds at depth 0, whatever its name.
            return ["search", "--maxdepth", "0", "", "windowfocus", "--sync"]
        case WindowResize(width, height):
            return ["windowsize", "--sync", target.wid, str(width), str(height)]
