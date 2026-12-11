# Buckminster

[![Language: Rust](https://img.shields.io/badge/language-Rust-orange)](https://www.rust-lang.org/) [![Language: C#](https://img.shields.io/badge/language-C%23-blue)](https://docs.microsoft.com/en-us/dotnet/csharp/) [![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://opensource.org/licenses/MIT)

[![Build status](https://img.shields.io/github/actions/workflow/status/zorbathut/buckminster/ci.yml?branch=dev)](https://github.com/zorbathut/buckminster/actions?query=workflow%3Aci+branch%3Adev) [![Support](https://img.shields.io/discord/703688553707601962?label=support&logo=discord)](https://discord.gg/vQv9DMA)

Buckminster is a game engine written in Rust and C#, using Rust for low-level performance-sensitive things and C# for game code. It's intended to be scalable to all sizes of game development, from solo non-programmer indie studios to the largest of AAAA studios, with clean modular design, vast cross-platform capability, and easy customizability, using all the design and interface tricks the author has used over 25 years of game industry experience.

It is nowhere near usable for this yet. Like. Seriously. I cannot overstate this enough. That's a hilariously ambitious set of plans, which function more as guidelines than anything I expect to reach in a decade, and *I* haven't yet made a game with this. You should probably not either.

But if this kind of thing sounds interesting, [come visit Discord](https://discord.gg/vQv9DMA). I encourage you to tell me what you're looking for!

## Status

Currently working on fundamental foundation pieces. Most notably, the Rust/C# FFI, run targets for Linux desktop and Web export, and the absolute core of the game engine.

Current major checklist:

* Low-level rendering
* High-level rendering
* Mouse/keyboard
* User interface widgets (including text)
* Proper "game module" concept
* Release exporting
* Start trying to port Godot UI examples over
* Asset importing
* Native Windows support
* Declare the game engine "ready for basic user-interface games that can be written by a programmer"

Things that are planned so long-term that I'm ordering them alphabetically instead of chronologically:

* 2d game rendering
* 3d rendering
* Accessibility
* Android
* Animation
* Async load (*performant* async load)
* Audio
* Console (Playstation, Xbox, Switch, all presumably out of tree)
* Controller support
* Crash reporting and telemetry
* Debug tooling and introspection (CPU, GPU, CPU memory, GPU memory, hitch, GC objects, etc)
* ECS
* HDR
* iOS
* Localization
* Mac
* Modding/DLC support
* Netplay
* Particle systems
* Pathfinding
* Physics
* Scene system
* Shadergraph
* Steam Native Linux
* VR
* WYSIWYG editor

I cannot emphasize "this is a marathon, not a sprint" enough.

`PLAN.md` has a vibecoded milestone plan that I barely pay attention to, and `CHANGELOG.md` technically records what has landed but I'm not trying to keep this readable until a major release.

## Run targets

| Target | What it is |
|---|---|
| `linux` | Native desktop |
| `web` | Browser, via emscripten and the .NET wasm build |
| `wasm-desktop` | The same wasm build hosted by Node |

## Getting started

Currently probably requires Linux. Come pester me on Discord if you want to run this on something that isn't Linux.

You need git and Python 3.10 or newer. The tool uses what you already have (your rustup, a suitable .NET SDK, Node 24) and installs whatever is missing into this checkout's `.tools/` directory: the pinned Rust toolchain, the .NET SDK and its wasm workload, Node, the wgpu-native and DXC prebuilts, and the pinned Chrome the browser tests run on. `./tool.bat provision user-wide` installs into your user directories instead, shared by every checkout. Anything that needs admin rights to install (a C++ compiler, the test display tools) is offered as the exact command, which runs only if you say so. (Please report any errors!)

There is one entry point, `tool.bat`, which runs under both sh and cmd:

```
./tool.bat build       # build everything: Rust, generated bindings, C#
./tool.bat test        # the native test suites, then the static checks
./tool.bat test-all    # the full matrix: Rust and C# tests on all three targets, plus the demo's desktop and web smokes
./tool.bat check       # rustfmt, clippy, pyright; never modifies anything
./tool.bat api         # regenerate the public API dump in docs/api
./tool.bat provision   # where missing toolchains install: local (.tools/, the default) or user-wide
```

The demo game lives outside the engine's source as a Buckminster project. This runs it in a window until Escape or the close button; with `--headless` it runs 100 ticks without a window and exits, which is what the test matrix uses as its smoke test.

```
./tool.bat run demo/usergame [--headless]
```

The same game runs in the browser: this builds its web executable and serves the page at http://127.0.0.1:8000/ until Ctrl+C (WebGPU needs Chrome or Edge 137 or later).

```
./tool.bat serve demo/usergame [port]
```

A release of it, as a folder of static files to upload (`game/`) and the debug files kept beside it (`symbols/`); `linux-x64` and `windows-x64` export the desktop game instead, each on its own OS.

```
./tool.bat export demo/usergame web-release-aot ../usergame-export
```

Run cargo directly only from inside `src/`, where the pinned toolchain file lives.

There isn't really a good way to "build a game on this" yet. Marathon and all that. Come pester me on Discord.

## Architecture and Philosophy

Buckminster is a microkernel-inspired game engine. All the game functionality is built into a series of modules, which can be included, or not, at will. Abstraction barriers are therefore enforced by the build system, vastly reducing the difficulty of removing individual modules. Libraries will be designed to allow full determinism (with some sacrifices).

Most importantly: The default way to write anything must be simple, even at the cost of power and performance. However, power and performance *must* be available if needed, a la carte and without requiring extensive game-wide rewrites.

Cross-version stability guarantees will be provided. I know how they're going to work! Right now none of them exist. I am aware they're important, but I will reiterate once again that nobody should be actually building a game on this.

Everything should have automated tests. Near-100% test coverage is a starting point. Tests include performance, rendering output, and user interactions, to the greatest extent possible.

This engine is heavily AI-coded, and the existence of good AI tools was a large nucleation site for starting this. Despite that, I don't plan to make this "an AI engine". I'm not personally interested in integrating generative AI into game design or in-game character behavior. Perhaps other people will do that, but this will never be mandatory; this engine is intended to be suitable for people who want to do the game-relevant parts by hand.

That said, if you hate AI and anything built by it, you probably shouldn't use this engine.

## Layout

Source is organized by module, not by language. A module that spans both languages has a `rust/` and a `cs/` directory side by side.

| Path | Contents |
|---|---|
| `src/core` | The engine core: kernel primitives, FFI rails, and logging in Rust; `Engine`, the module registry, `MainLoop`, and `Log` in C# |
| `src/ffi-macros`, `src/ffi-dump` | The binding generator's Rust half: attribute macros on ordinary Rust code, and the metadata dump the C# emitter reads |
| `src/input`, `src/windowing` | Keyboard and window event vocabularies and their C# modules |
| `src/rll`, `src/webgpu-sys` | The low-level rendering layer and the raw WebGPU bindings beneath it |
| `src/rhl` | The high-level rendering layer: shader sets, materials, meshes and passes |
| `src/general` | General-purpose managed code, such as the seeded PRNG (likely slated for removal) |
| `src/wasm-root` | The Rust link root for the two wasm targets |
| `src/host-desktop`, `src/host-web` | The desktop and web hosts, which a project's generated executables call |
| `src/test-wasm` | The wasm test host: the C# suite under Node and in the browser |
| `demo/usergame`, `demo/empty` | Two Buckminster projects built outside the engine's source: the demo game (`./tool.bat run demo/usergame`), and a project with no code at all |
| `src/test-support`, `src/test-support-windowing`, `src/test-support-rll`, `src/api-dump` | Shared test infrastructure, the windowing and render test harnesses, and the extractor behind the `docs/api` dump |
| `tools` | The build tooling behind `tool.bat`, all Python |
| `docs/api` | The generated public API of every module, committed so API changes show up as diffs |

## Documentation

- `docs/api/`: the current public API, one file per module.
- `CLAUDE.md`: the working conventions the repo is developed under: workflow, style, commenting, and testing rules.

The rest of the files are frankly not heavily reviewed and should be taken with much salt. This will be cleaned up in time.

- `ARCHITECTURE.md`: the load-bearing decisions and conventions, from the FFI doctrine to coordinate systems.
- `PLAN.md`: the milestone plan and the reasoning behind the foundation choices.
- `CHANGELOG.md`: every user-facing change.
- `docs/wasm-toolchain.md`: the pinned wasm toolchain set and how to re-verify it after a bump.

## License

MIT. See `LICENSE`.
