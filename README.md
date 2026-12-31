# Buckminster

[![Language: Rust](https://img.shields.io/badge/language-Rust-orange)](https://www.rust-lang.org/) [![Language: C#](https://img.shields.io/badge/language-C%23-blue)](https://docs.microsoft.com/en-us/dotnet/csharp/) [![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://opensource.org/licenses/MIT)

[![Build status](https://img.shields.io/github/actions/workflow/status/zorbathut/buckminster/ci.yml?branch=dev)](https://github.com/zorbathut/buckminster/actions?query=workflow%3Aci+branch%3Adev) [![Support](https://img.shields.io/discord/703688553707601962?label=support&logo=discord)](https://discord.gg/vQv9DMA)

Buckminster is a game engine written in Rust and C#, using Rust for low-level performance-sensitive things and C# for game code. It's intended to be scalable to all sizes of game development, from solo non-programmer indie studios to the largest of AAAA studios, with clean modular design, vast cross-platform capability, and easy customizability, using all the design and interface tricks the author has used over 25 years of game industry experience.

It is nowhere near usable for this yet. Like. Seriously. I cannot overstate this enough. That's a hilariously ambitious set of plans, which function more as guidelines than anything I expect to reach in a decade, and *I* haven't yet made a game with this. You should probably not either.

But if this kind of thing sounds interesting, [come visit Discord](https://discord.gg/vQv9DMA). I encourage you to tell me what you're looking for!

## Status

Currently working on fundamental foundation pieces. Next milestones:

* UI-heavy recognizably-gamelike projects
* Simple platformer
* Port my own game over to it
* Add support for other major platforms (mac exports, android, iphone, ARM linux/windows)
* Declare the game engine "ready for basic user-interface games that can be written by a programmer"

Things that are implemented in a prototype state:

* Low-level rendering API
* High-level rendering API
* Mouse/keyboard
* User interface widgets (including text)
* Proper "game module" concept
* Release exporting (Android's is incomplete, for very early prototypes only)
* Support for Linux, Windows, macOS, and web browsers
* Runtime texture loading

Things that are planned so long-term that I'm ordering them alphabetically instead of chronologically:

* 2d game rendering
* 3d rendering
* Accessibility (partly supported)
* Animation
* Asset importing
* Async load (*performant* async load)
* Audio
* Console (Playstation, Xbox, Switch, all presumably out of tree)
* Controller support
* Crash reporting and telemetry
* Debug tooling and introspection (CPU, GPU, CPU memory, GPU memory, hitch, GC objects, etc)
* ECS
* HDR
* Localization
* Modding/DLC support
* Netplay
* Particle systems
* Pathfinding
* Physics
* Scene system
* Shadergraph
* VR
* WebGL support
* WYSIWYG editor

I cannot emphasize "this is a marathon, not a sprint" enough.

`PLAN.md` has a vibecoded milestone plan that I barely pay attention to, and `CHANGELOG.md` technically records what has landed but I'm not trying to keep this readable until a major release.

## Build targets

| Target | Builds on | What it is |
|---|---|---|
| `linux-x64` | Linux, x64 | Native desktop, self-contained: no .NET install needed to run it. Runs on glibc 2.28 (2018) or newer, whatever you export on; [what else it needs](docs/supported-versions.md#linux) |
| `linux-arm64` | Linux, ARM64 | The same for ARM64 |
| `windows-x64` | Windows, x64 | Native desktop, self-contained |
| `windows-arm64` | Windows, ARM64 | Native desktop, self-contained |
| `macos-arm64` | macOS, not yet | Native desktop on Apple silicon: runs from the dev tools today, full export needs someone with Apple hardware willing to help |
| `web-release` | Linux, Windows, macOS | Browser, interpreted .NET; a folder of static files to upload |
| `web-release-aot` | Linux, Windows, macOS | Browser, .NET compiled ahead of time to wasm: bigger download, faster game code |
| `web-release-aot-threads` | Linux, Windows, macOS | Browser, AOT with threads. **Not safe to ship yet:** a bug in .NET crashes it at random, mostly once C# runs on more than one thread, so the export refuses without `--allow-unsafe-threads`. The host must send cross-origin isolation headers, which the export prints |
| `android-bundle` | Linux, x64 | Phones with Android 13 or newer, as the app bundle Google Play takes. **Incomplete, for very early prototypes only:** a game's content takes its space twice, and none has been published this way yet |
| `android-apk` | Linux, x64 | The same as an APK, which installs directly. Just as incomplete |

## Getting started

Currently runs on Linux and Windows, x64 and ARM64 both, and on macOS on Apple silicon. Come pester me on Discord if you want to run this on something else.

Install Git plus Python 3.10 or newer. Run `./tool.bat provision` and it'll do its best to sort things out; it won't install anything outside its local directories without permission. If you want things installed user-wide, which is a lot more space-efficient if you have more than one git checkout, `./tool.bat provision user` does that, and `./tool.bat provision system` prefers your system's package manager. Anything that needs admin rights to install (a C++ compiler, the test display tools) is offered as the exact command, which runs only if you say so. (Please report any errors!)

There is one entry point, `tool.bat`, which runs under both sh and cmd:

```
./tool.bat build            # build everything: Rust, generated bindings, C#
./tool.bat run <project>    # build a project and run it natively in a window, on a Mac in the iOS Simulator (--target ios-simulator), or on Linux on Android, on an emulator or your phone (--target android-emulator, android-device)
./tool.bat serve <project>  # build a project for the web and serve it locally
./tool.bat test-project <project> [--filter "Name~Inventory"]   # build a project's tests and run them, all or some
./tool.bat export <project> <target> <out-dir>   # build a release for one of the targets above

./tool.bat test             # the engine's native test suites, then the static checks and the placeholder check
./tool.bat test-all         # the full matrix: tests and smokes on all targets
./tool.bat coverage         # how much of the engine the tests cover on Linux desktop (Linux only)
./tool.bat placeholders     # list the draft text still waiting for its real words; fails if there is any
./tool.bat check            # rustfmt, clippy, pyright; never modifies anything
./tool.bat api              # regenerate the public API dump in docs/api
./tool.bat provision        # where missing toolchains install: local (.tools/, the default) or user-wide
./tool.bat notices --wgpu-native   # regenerate wgpu-native's committed license notices, after bumping its pin
./tool.bat webgpu-bindgen   # regenerate the committed WebGPU bindings, after bumping the headers
```

The demo games live outside the engine's source as Buckminster projects.

| Project | What it is |
|---|---|
| `demo/raymarch` | A small GPU tech demo: a raymarched signed-distance scene in one full-screen pixel shader. Drag to orbit, wheel to zoom, click to send a pulse, Space to change scene |
| `demo/pong` | A port of Godot's `2d/pong` demo onto the scenegraph: two paddles on held keys (W/S and Up/Down) and a ball that speeds up, on a 640x400 canvas scaled by whole steps |
| `demo/empty` | A project with no code at all: it lists the stage, so it opens a window titled with its name that quits on close |

To run natively:

```
./tool.bat run demo/pong
```

To run in the browser (WebGPU needs a reasonably modern browser):

```
./tool.bat serve demo/pong [port] [--release] [--aot] [--threads]
```

`--threads` isn't safe yet: a bug in .NET crashes such a build at random, so it needs `--allow-unsafe-threads` too.

To export as a native platform release, as a folder of files to zip and ship (`game/`) and the debug files kept beside it (`symbols/`):

```
./tool.bat export demo/pong linux-x64 ../destination-directory-native
```

And the same, except for a web server to serve up to web browsers:

```
./tool.bat export demo/pong web-release-aot ../destination-directory-web-aot
```

And for Android, which isn't usable for more than very early prototypes yet. The project has to say what a phone needs to know of it, in its `project.xml` (each field is described in ARCHITECTURE.md, "Phone apps"):

```xml
<app>
    <id>com.mystudio.mygame</id>
    <version>1.2.0</version>
    <build>7</build>
    <icon>
        <foreground>art/icon-front.png</foreground>
        <background>art/icon-back.png</background>
    </icon>
    <orientation>landscape</orientation>
</app>
```

And you sign it with a key of your own, whose password the export asks for. Java's `keytool -genkeypair -keystore ~/mygame.jks -alias upload -keyalg RSA -keysize 4096 -validity 10000` makes one. Keep it and its password safe: a player with an APK can't update to one signed with another key, and for a bundle it is how Google Play knows that an upload is yours.

```
./tool.bat export <project> android-bundle ../destination-directory-android --keystore ~/mygame.jks --key-alias upload
```

Run cargo directly only from inside `src/`, where the pinned toolchain file lives.

In theory you can build a game on this! There is, as yet, no tutorial. Marathon and all that. Come pester me on Discord.

## Architecture and Philosophy

Buckminster is a microkernel-inspired game engine. All the game functionality is built into a series of modules, which can be included, or not, at will. Abstraction barriers are therefore enforced by the build system, vastly reducing the difficulty of removing individual modules. Libraries will be designed to allow full determinism (with some sacrifices).

Most importantly: The default way to write anything must be simple, even at the cost of power and performance. However, power and performance *must* be available if needed, a la carte and without requiring extensive game-wide rewrites.

Cross-version stability guarantees will be provided. I know how they're going to work! Right now none of them exist, this thing is unstable ground and *will* break your code. I am aware stability is important, but I will reiterate once again that nobody should be actually building a game on this except *maybe* me and masochists.

Everything should have automated tests. Near-100% test coverage is a starting point. Tests include performance, rendering output, and user interactions, to the greatest extent possible.

This engine is heavily AI-coded, and the existence of good AI tools was a large nucleation site for starting this. Despite that, I don't plan to make this "an AI engine". I'm not personally interested in integrating generative AI into game design or in-game character behavior. Perhaps other people will do that, but this will never be mandatory; this engine is intended to be suitable for people who want to do the game-relevant parts by hand.

That said, if you hate AI and anything built by it, you probably shouldn't use this engine. I'd tell you go yell at the Big Walk guys some more instead, but they don't deserve it. So don't do that. Find something more productive to do.

## Layout

Source is organized by module, not by language. A module that spans both languages has a `rust/` and a `cs/` directory side by side.

| Path | Contents |
|---|---|
| `src/core` | The engine core: kernel primitives, FFI rails, and logging in Rust; `Engine`, the module registry, `MainLoop`, and `Log` in C# |
| `src/ffi-macros`, `src/ffi-dump` | The binding generator's Rust half: attribute macros on ordinary Rust code, and the metadata dump the C# emitter reads |
| `src/input`, `src/windowing` | Keyboard and window event vocabularies and their C# modules |
| `src/rll`, `src/webgpu-sys` | The low-level rendering layer and the raw WebGPU bindings beneath it |
| `src/rhl` | The high-level rendering layer: shader sets, materials, meshes and passes |
| `src/stage` | The stage: a project's main window, its rendering set up and its frame, which a game draws into through layers; the package a project lists to get a window without code |
| `src/text` | Text: shaping, line breaking and glyph rasterizing in Rust (Parley, ICU4X, skrifa), with `FontLibrary` and text layout exposed to C# |
| `src/ui` | The retained UI: the widget tree, its layout engine, styles, painting and drawing, C# only |
| `src/ui-reactive` | The reactive layer over the UI: describe a UI as plain C# over your own model objects, and each rebuild reconciles the widget tree |
| `src/ui-windowing` | The glue between a UI and a window: fitting its scale and size to the window, and feeding it the window's mouse, keys and text |
| `src/format-png-read` | Reading PNG files into an `Image<Rgba8>`, a package a project lists if it reads PNGs |
| `src/compat-godot` | Help porting Godot games: today Godot's C# value types (vendored from GodotSharp, in namespace `Godot`) and conversions to and from Buckminster's |
| `src/shader-compile` | The shader compiler's Rust half: turns DXC's output for each HLSL file into WGSL, and reports its resources and vertex inputs for binding |
| `src/test-macros`, `src/test-support-text` | The Rust `#[test]` wrapper the engine's tests use, and the fonts the text tests register |
| `src/general` | General-purpose managed code |
| `src/wasm-root` | The Rust link root for the two wasm targets |
| `src/host-desktop`, `src/host-web` | The desktop and web hosts, which a project's generated executables call |
| `src/host-android`, `src/host-android-app` | The Android host: the engine's side of it, and the C# that needs Android's own framework |
| `src/host-ios`, `src/launcher-ios` | The iOS host, for the iOS Simulator only so far, and the executable of its apps, which starts .NET |
| `src/test-wasm`, `src/test-ios` | The test hosts `dotnet test` can't reach: the C# suite under Node and in the browser, and in the iOS Simulator |
| `src/test-support`, `src/test-support-windowing`, `src/test-support-rll`, `src/api-dump` | Shared test infrastructure, the windowing and render test harnesses, and the extractor behind the `docs/api` dump |
| `tools` | The build tooling behind `tool.bat`, all Python |

## Documentation

- `docs/api/`: the current public API, one file per module.
- `CLAUDE.md`: the working conventions the repo is developed under: workflow, commits, architecture review and testing rules; `CLAUDE-code-style.md`, which it imports, holds the code style, commenting and naming rules.
- `CHANGELOG.md`: every user-facing change.

The rest of the files are frankly not heavily reviewed and should be taken with much salt. This will be cleaned up in time.

- `ARCHITECTURE.md`: the load-bearing decisions and conventions, from the FFI doctrine to coordinate systems.
- `PLAN.md`: the milestone plan and the reasoning behind the foundation choices.
- `docs/wasm-toolchain.md`: the pinned wasm toolchain set and how to re-verify it after a bump.

## License

MIT. See `LICENSE`.
