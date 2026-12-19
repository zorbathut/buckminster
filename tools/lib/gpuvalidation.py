"""GPU validation (`--gpu-validation`): the graphics backend's own checks, switched on for what a command runs. The engine reads the level from GPU_VALIDATION_ENV when it creates its WebGPU instance (src/rll/rust/validation.rs); the Vulkan loader and Metal read their own variables at process start. All of it is the environment of a process, so a command sets it in its own, which every child inherits, and browsers are launched without it. ARCHITECTURE.md "GPU validation"."""

import enum
import os
from collections.abc import Mapping

from lib import matrix
from lib import toolchains
from lib.vocabulary import Entry

# The engine's switch; src/rll/rust/validation.rs ENV reads it.
GPU_VALIDATION_ENV = "BUCKMINSTER_GPU_VALIDATION"
_VK_ADD_LAYER_PATH = "VK_ADD_LAYER_PATH"
_MTL_DEBUG_LAYER = "MTL_DEBUG_LAYER"
_MTL_SHADER_VALIDATION = "MTL_SHADER_VALIDATION"
_VK_LAYER_MESSAGE_ID_FILTER = "VK_LAYER_MESSAGE_ID_FILTER"
# What the Vulkan layer reports about itself rather than about the engine, kept out of the log through the layer's own filter: GPU-assisted validation adjusting a device limit to make room for its instrumentation.
_LAYER_SELF_NOTICES = ("WARNING-Setting-Limit-Adjusted",)


class Level(enum.Enum):
    OFF = "off"
    ON = "on"
    GPU_ASSISTED = "gpu-assisted"

    @property
    def description(self) -> str:
        """What it checks, as `--help` lists it."""
        return _DESCRIPTIONS[self]


# What test and test-all run at (owner, 2026-12-19): validated, so CI and remote runs are too.
TEST_DEFAULT = Level.ON

_DESCRIPTIONS = {
    Level.OFF: "no backend validation (WebGPU's own checks still run)",
    Level.ON: "the backend's API validation: the Vulkan validation layer, D3D12's debug layer, Metal's API validation",
    Level.GPU_ASSISTED: "on, plus shaders instrumented to check their own accesses on the GPU; much slower",
}


def entries(host: matrix.Platform) -> list[Entry[Level]]:
    """The levels, for a command's --gpu-validation; every one runs on every host."""
    return [Entry(level.value, level, note=level.description) for level in Level]


def needs(command_needs: frozenset[toolchains.Need], level: Level) -> frozenset[toolchains.Need]:
    """A command's toolchain needs at `level`, given the needs of everything it would run validated (Need.GPU_VALIDATION among them where something renders): at `off`, without the layers, so it runs on a machine that lacks them."""
    if level is Level.OFF:
        return command_needs - {toolchains.Need.GPU_VALIDATION}
    return command_needs


def variables(level: Level, platform: matrix.Platform, layer_dir: str | None, inherited: Mapping[str, str]) -> dict[str, str]:
    """What a process at `level` sets in its environment on `platform`: the engine's switch always, so an inherited level can't leak through, and when validating, VK_ADD_LAYER_PATH for a layer the loader wouldn't find (`layer_dir`) and the layer's filter of its own notices, each ahead of what's `inherited`, and Metal's variables on macOS. At off it leaves the backends' own variables as it found them, so a user's hand-set ones still apply."""
    result = {GPU_VALIDATION_ENV: level.value}
    if level is Level.OFF:
        return result
    if layer_dir is not None:
        result[_VK_ADD_LAYER_PATH] = _joined(layer_dir, inherited.get(_VK_ADD_LAYER_PATH), os.pathsep)
    if platform is not matrix.Platform.MACOS:
        result[_VK_LAYER_MESSAGE_ID_FILTER] = _joined(",".join(_LAYER_SELF_NOTICES), inherited.get(_VK_LAYER_MESSAGE_ID_FILTER), ",")
    else:
        result[_MTL_DEBUG_LAYER] = "1"
        if level is Level.GPU_ASSISTED:
            result[_MTL_SHADER_VALIDATION] = "1"
    return result


def _joined(ours: str, inherited: str | None, separator: str) -> str:
    return ours if not inherited else ours + separator + inherited


def apply(level: Level, tc: toolchains.Toolchains) -> None:
    """Sets `level`'s variables in this process's environment, which every child inherits (the tool process is one run, and its environment is that run's). The layers come from `tc`, where the command resolved them: a selection with nothing that renders natively resolves none, and gets the level alone."""
    layer_dir = tc.vulkan_layer_dir if level is not Level.OFF and tc.has(toolchains.Need.GPU_VALIDATION) else None
    os.environ.update(variables(level, matrix.Platform.current(), layer_dir, os.environ))


def inherited_level() -> Level:
    """The level this process inherited from the command that started it (a test-all row's child), off when none was set."""
    value = os.environ.get(GPU_VALIDATION_ENV, Level.OFF.value)
    try:
        return Level(value)
    except ValueError:
        raise RuntimeError(f"{GPU_VALIDATION_ENV} is {value!r}; it takes " + ", ".join(level.value for level in Level)) from None


def without(env: Mapping[str, str]) -> dict[str, str]:
    """`env` minus every variable validation sets, for a browser: Metal's would validate the browser's own GPU process, which isn't ours to check."""
    removed = {GPU_VALIDATION_ENV, _VK_ADD_LAYER_PATH, _VK_LAYER_MESSAGE_ID_FILTER, _MTL_DEBUG_LAYER, _MTL_SHADER_VALIDATION}
    return {name: value for name, value in env.items() if name not in removed}
