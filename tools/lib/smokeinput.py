"""The smokes' input vocabulary: what a step does to the window under test, as values, so each input driver is a backend that says it its own way (xdotool_args for X, WebDriverInput for WebDriver Actions). A key is named by its W3C UI Events code, the engine's KeyCode vocabulary, so a step reads as the key the demo logs. Pinned by smokeinput_test.py."""

import enum
from collections.abc import Sequence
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


class Driver(enum.Enum):
    """How a smoke puts input into a browser's page, which decides what it can drive: xdotool's real X input reaches the window and the screen (zoom, a mouse leaving the window, the window's size); WebDriver Actions reach only the viewport."""
    XDOTOOL = "xdotool"
    WEBDRIVER = "webdriver"
    # Nothing: the page is only watched (websmoke._run_android).
    NONE = "none"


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


# WebDriver's key values for the codes that aren't a letter: its normalized key values ("Keyboard actions"), where left and right modifiers are distinct keys.
_WEBDRIVER_KEYS = {
    "ShiftLeft": "",
    "ShiftRight": "",
    "ControlLeft": "",
    "AltLeft": "",
    "MetaLeft": "",
    "Escape": "",
    "Backspace": "",
    "Tab": "",
    "F2": "",
    "F3": "",
    "F4": "",
    "F5": "",
}
_WEBDRIVER_BUTTONS = {Button.LEFT: 0, Button.MIDDLE: 1, Button.RIGHT: 2, Button.BACK: 3, Button.FORWARD: 4}
_WEBDRIVER_KEY_MOTIONS = {Motion.TAP: ("keyDown", "keyUp"), Motion.DOWN: ("keyDown",), Motion.UP: ("keyUp",)}
_WEBDRIVER_BUTTON_MOTIONS = {Motion.TAP: ("pointerDown", "pointerUp"), Motion.DOWN: ("pointerDown",), Motion.UP: ("pointerUp",)}
# One notch as a WebDriver scroll's CSS pixels: host-web counts notches by the legacy wheelDelta, 120 to a notch (wheel_notches), and Safari reports a scroll of n pixels as a wheelDelta of 3n.
WEBDRIVER_NOTCH = 40


def webdriver_key(code: str) -> str:
    """The WebDriver key value for a W3C key code; raises ValueError for a code the smokes have no value for."""
    if len(code) == 4 and code.startswith("Key") and code[3].isupper():
        return code[3].lower()
    if code in _WEBDRIVER_KEYS:
        return _WEBDRIVER_KEYS[code]
    raise ValueError(f"no WebDriver key value for the key code {code!r}")


class WebDriverInput:
    """Actions as the body of one WebDriver Actions call (POST /actions), for a page whose canvas fills the viewport from its corner at device pixel ratio `scale`. A call's actions run one tick each, in order, every source pausing through the others' ticks. Safaridriver forgets a key held from an earlier call once a call presses another, and never delivers its release, so whatever goes down in a call must come up in it: callers group the steps from a press to the last release (WebDriverGroup). It tracks the pointer, which a wheel scrolls at, and refuses what WebDriver can't do: a pointer can't leave the viewport, and the window isn't an action."""

    def __init__(self, scale: float) -> None:
        self._scale = scale
        self._pointer = (0, 0)

    def sources(self, actions: Sequence[Action]) -> list[dict[str, object]]:
        ticks = [tick for action in actions for tick in self._ticks(action)]
        sources: list[dict[str, object]] = []
        for kind, make in (("key", _key_source), ("pointer", _pointer_source), ("wheel", _wheel_source)):
            if any(tick_kind == kind for tick_kind, _ in ticks):
                sources.append(make([body if tick_kind == kind else {"type": "pause"} for tick_kind, body in ticks]))
        return sources

    def _ticks(self, action: Action) -> list[tuple[str, dict[str, object]]]:
        """`action` as ticks, each the kind of source it belongs to and its body."""
        match action:
            case Key(code, motion):
                return [("key", {"type": kind, "value": webdriver_key(code)}) for kind in _WEBDRIVER_KEY_MOTIONS[motion]]
            case Burst(actions):
                return [tick for action in actions for tick in self._ticks(action)]
            case MouseMove(x, y):
                self._pointer = (round(x / self._scale), round(y / self._scale))
                return [("pointer", {"type": "pointerMove", "origin": "viewport", "x": self._pointer[0], "y": self._pointer[1]})]
            case MouseButton(button, motion):
                return [("pointer", {"type": kind, "button": _WEBDRIVER_BUTTONS[button]}) for kind in _WEBDRIVER_BUTTON_MOTIONS[motion]]
            case Wheel(x, y):
                # A scroll's deltas run the other way from wheelDelta's: positive scrolls down and right.
                return [("wheel", {"type": "scroll", "origin": "viewport", "x": self._pointer[0], "y": self._pointer[1], "deltaX": x * WEBDRIVER_NOTCH, "deltaY": -y * WEBDRIVER_NOTCH})]
            case MouseLeave():
                raise ValueError("a WebDriver pointer can't leave the viewport")
            case WindowFocus() | WindowUnfocus() | WindowResize():
                raise ValueError(f"{action} is the window's, not a WebDriver action")


class WebDriverGroup:
    """Collects actions until nothing they pressed is still down, which is when WebDriverInput can send them as one call."""

    def __init__(self) -> None:
        self.actions: list[Action] = []
        self._down: set[str | Button] = set()

    def add(self, action: Action) -> bool:
        """Adds `action`; True when everything pressed so far has come up again."""
        self.actions.append(action)
        for key in action.actions if isinstance(action, Burst) else [action]:
            match key:
                case Key(code, Motion.DOWN):
                    self._down.add(code)
                case Key(code, Motion.UP):
                    self._down.discard(code)
                case MouseButton(button, Motion.DOWN):
                    self._down.add(button)
                case MouseButton(button, Motion.UP):
                    self._down.discard(button)
                case _:
                    pass
        return not self._down


def _key_source(actions: list[dict[str, object]]) -> dict[str, object]:
    return {"type": "key", "id": "keyboard", "actions": actions}


def _pointer_source(actions: list[dict[str, object]]) -> dict[str, object]:
    return {"type": "pointer", "id": "mouse", "parameters": {"pointerType": "mouse"}, "actions": actions}


def _wheel_source(actions: list[dict[str, object]]) -> dict[str, object]:
    return {"type": "wheel", "id": "wheel", "actions": actions}
