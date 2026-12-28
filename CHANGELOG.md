# Changelog
All notable changes to this project will be documented in this file.

## [unreleased]

### Added

- The stage: a project's game shell, with or without code: its scene trees, which it ticks with a per-tick snapshot of the main window's input, refusing live window and gamepad input inside them, and its main window, which a game draws into through layers (`stage` package, `ModuleStage`, `IStageLayer`, `SceneTrees`, `InputFrame`, `SimLockout`).
- Setup and teardown for a game's code entry, once the engine is up and before it shuts down (`IUsergame.Started`, `IUsergame.Stopping`), and the boot list for a host composing its own engine (`HostBoot.BootList`).
- Touch input (`Window.Touch`, `InputFrame.Touches`, `UiWindowInput.UnusedTouch`), on the web.
- The part of a window the system leaves clear (`Window.SafeArea`, `InputFrame.SafeArea`).
- Suspending and resuming the app (`Engine.IsSuspended`), which a web page does as it is hidden and shown.
- Render surfaces outliving their native window (`render_surface_window_release`, `render_surface_window_return`).
- Frames for a host whose platform calls it for each one (`HostFrames`, `buckminster_core::frames`).
- What phone hosts share (`HostPhone`, `HostConsole`, `buckminster_windowing::phone`).
- The desktop host on macOS (Apple silicon).
- ARM64 Linux and Windows: building, testing and exporting games (`linux-arm64`, `windows-arm64`).
- Projects run in the iOS Simulator (`./tool.bat run --target ios-simulator`).
- Gamepad input (`ModuleGamepad`, `Gamepad`), on in every project that uses the gamepad package, with or without code (`UsergameContext.PackageModules`).
- License notices for a game's own third-party files, from the license files kept beside them (`notices/game.txt`).
- Build types for running a game, from everything optimized to everything debuggable, with the game or the engine debuggable in between (`./tool.bat run --configuration`).
- GPU validation: the graphics backend's own checks of a game's GPU use (`--gpu-validation`, `BUCKMINSTER_GPU_VALIDATION`).
- A flag on log records that no engine call of the receiving thread logged, such as a graphics driver's (`LogRecord.IsBackground`).
- Lock-order checking for Rust locks (`buckminster_core::lock`, `lock_class!`).
- Design-resolution fits for any surface (`FitResult`), and for a window's UI, with a player-set UI size (`UiWindowFit.Policy`, `UiWindowFit.UserScale`).
- UI roots placed anywhere on their surface, such as letterboxed (`UiRoot.Origin`).
- Zoom for any part of a UI (`Node.Zoom`).
- A scenegraph whose trees clone, save and checksum (`scene` package, `SceneTree`, `Node`), with a random stream per tree (`Node.Random`), overlap-reporting areas (`Area2D`), and drawing for its 2D trees: sprites, flat rects and a camera with its fit (`scene-render` package, `SceneLayer2D`, `Sprite2D`, `ColorRect`, `Camera2D`).
- A 2D affine transform (`Transform2F`).
- Length and normalization for float vectors (`Vector2F.Length`, `Vector2F.Normalized`).
- Restoring a random stream from its state (`RngStream.FromState`).
- Scissor rects for render passes (`RenderPassEncoder.SetScissorRect`, `Pass.SetScissor`).
- Serializing, cloning and checksumming game state with Dec (`dec` package).
- Experimental API, which a project sees only by opting into its feature (`<experimental>` in `project.xml`).
- Opting into the binding- and host-facing APIs (`<audiences>` in `project.xml`).
- Testing: offscreen render surfaces for a project's own tests (`ModulePlatformFakeRendering`), a game's boot list composed as the host composes it (`UsergameBoot`), and GPU validation by default in `./tool.bat test` and `test-all`.
- Tooling: building and testing on macOS, the engine's test suites in the iOS Simulator (`./tool.bat test-all --target ios-simulator`), the web build in Safari (`-safari` rows), and a choice of where missing tools install, in the checkout, user-wide or through the system's package manager, remembered and overridable per run (`./tool.bat provision local|user|system`, `--local`, `--user`, `--system`, `BUCKMINSTER_INSTALL_SCOPE`), and a check that no draft text is left in the engine or its demos (`./tool.bat placeholders`).

### Breaking

- `HostWeb.Start`'s task lasts until the engine shuts down, and fails with an exception a frame throws, in place of completing once the engine runs.
- A UI root's content beyond its size (`UiRoot.SurfaceSize`), such as an unclamped popup, is cut off: it no longer draws or takes input. A root smaller than its target draws without a warning.
- A project whose tree holds a license file that can't ship (empty, not text, or crediting nothing in `content/`) or a text file named almost like one (`MyLicense.txt`) no longer builds.
- Remote test runs (`build/test_remote.py`) refuse commits without a `build/Dockerfile`.
- Project files, shader sets and shader modes are format 2, with every value a child element (`project.xml`, `.shaderset`, `shadermodes.xml`); format-1 files are refused.
- `RootRegistry::new` takes the kind's lock classes.
- `RidAllocator::leaks` is `RidAllocator::live`.
- The FFI macros take an item's API audience by name (`audience = "game"`) in place of the `public` flag.
- `IUsergame.Modules` is `IUsergame.Compose`.
- `./tool.bat provision user-wide` is `./tool.bat provision user`.
- A headless run (`--headless`) boots every package module and windowing's `ModuleWindow`, on a platform with no windows (`HostHeadlessPlatform`); a game tells it apart by `ModuleWindow.CanCreateWindows`. `IPlatformWindowing` has `CanCreateWindows`.
- A project with no code opens a window only when it lists the `stage` package, and one with neither code nor packages is refused; `NoCode` and `IHostPlatform.NoCodeModule` are gone.
- `UsergameContext`'s constructor, `HostBoot.Start`, `HostDesktop.Run` and `HostWeb.Start` take the project's package modules, and `HostBoot.Start` a platform for every run.
- Web windows keep touches to themselves (`touch-action: none`), so a finger on one doesn't scroll or zoom the page.
- `NativeWindowCreated`, which a platform's window creation returns, and `WindowMetrics::created` take the window's safe area.
- `UiWindowFit` writes `UiRoot.SafeArea`, replacing one a game set on a root it fits.
- A project's web page covers the whole screen (`viewport-fit=cover`), running under a phone's notch; `Window.SafeArea` says how far.
- `Engine.NotifyLifecycle` is gone, and `LifecycleEvent` no longer has `FocusGained` and `FocusLost`: a host pushes an `EventLifecycle` record, and focus is each window's (`Window.FocusChanged`).
- The binding- and host-facing APIs (`Buckminster.Ffi`, `<namespace>.Ffi`, `Buckminster.Host`, tagged `ApiAudience`) are out of a project's reach unless it opts into their audience (`<audiences>` in `project.xml`); a project's tests reach the host-facing API either way.
- Referencing `Buckminster.Core` no longer ships the desktop native library: a desktop executable imports `src/NativeDesktop.props` for it.
- A project's own csproj can't import `src/WasmLink.props` or `src/NativeDesktop.props`: the tooling's generated executables carry each platform's wiring.
- A project's library can't reference an engine csproj itself; it lists the packages it uses in `project.xml` (`<packages>`).
- A project's csprojs can't be named `Buckminster.Tests` or `Buckminster.Tests.*`, the names of the engine's own test assemblies, which see its internals.
- `byte_index` and `utf16_index` moved from `buckminster_text::editing` to `buckminster_general::unicode`, and `grapheme_lengths` is gone from the public API.
- Linux rendering needs a Vulkan driver, since OpenGL is never used: a machine without one fails render initialization, and one whose only Vulkan driver is software renders on the CPU.
- `./tool.bat export` builds an export's native library itself, so the `build-rust-export`, `build-rust-wasm-export` and `build-rust-wasm-export-threads` build targets are gone.
- The `build-rust-wasm-threads` build target is `build-rust-wasm-threads-release`, since threaded web builds link release-profile Rust.
- A key held while Meta (Command, the Windows key, Super) goes down and up comes up as Meta does, cancelled (`KeyEventData.Cancelled`), on every platform, and its later repeats and release are dropped.
- `EngineConfig.LogBufferCapacity` counts the waiting log records of each thread separately, in place of all threads' together.
- A log sink that throws still gets the rest of the call's records before the call throws, as an `AggregateException` if the sink threw several times.

### Improved

- The log names the modules a game started with, once they have all started.
- Third-party Rust libraries run optimized in development builds, many times faster.
- Exported games have integer overflow checks and the engine's Rust assertions on, lock-order checking included, as development builds do.
- Release web builds (`./tool.bat serve --release`) run the engine's Rust optimized.
- Web builds (`./tool.bat serve`, web exports) and `./tool.bat api` no longer build the desktop native library.
- Exports link only the native code of the packages a project uses (`project.xml`), and their license notices list only what they ship.
- Native stack traces end at their thread's own code, without std's thread start.
- Shader-build warnings for HLSL whose desktop Vulkan translation is SPIR-V Vulkan forbids, though drivers accept it (gfx-rs/wgpu#7696).
- `./tool.bat test-all --row` runs the named rows this host can run and reports the rest NOT RUN, rather than refusing the whole run.
- Testing: every project's smoke test checks that each module its packages declare started.
- Testing: the software Vulkan driver the GPU-less tests render on (lavapipe) installs into the checkout or user-wide, pinned, without a system package or admin rights, and the native GPU tests of `./tool.bat test` and `test-all` use it on Linux where the machine has no GPU (`BUCKMINSTER_SOFTWARE_VULKAN=pinned` skips a system lavapipe).

### Fixed

- Shader entry points whose HLSL name ends in a digit (`vs2`) incorrectly not found at run time, the generated constant naming them as HLSL did rather than as the WGSL does.
- wgpu-native's own warnings and errors on desktop incorrectly dropped instead of logged.
- Exact clears of 32-bit integer render targets to their largest value incorrectly issuing a draw whose instances overflow, which Metal's validation refuses.
- Threaded web builds (`--threads`) intermittently hanging in Safari.
- Threaded web builds (`--threads`) hanging when many threads or thread-pool tasks ran at once.
- `./tool.bat test-all` incorrectly failing to start on Python 3.11.
- Exports into another project's build output, or through a link into the tool's own, incorrectly allowed, where the recovery after a crashed run can delete them.
- The tool's recovery after a crashed run incorrectly failing on Windows when cargo's build dir is on another drive than the checkout.
- Tool commands on Windows incorrectly reading git's, cargo's and files' text in the system code page, which garbled or refused paths outside it (`C:\Users\José`).
- Mouse Back and Forward buttons in web builds incorrectly never pressing in Firefox on Linux when pressed alone.
- Web windows of threaded builds (`--threads`) opened under a still mouse pointer sometimes incorrectly treating the mouse as outside, dropping its moves, until it left and came back.
- Keys pressed right after a desktop window gained focus on X11 incorrectly lost, press and release both.
- Desktop windows on Wayland intermittently logging a spurious warning ("Received an event for non-existence source") when a repeating key was released, another pressed, or focus moved.
- Keys released while Command was held in macOS browsers incorrectly stayed held until pressed again.
- Web windows incorrectly kept their focus, and their held keys and mouse buttons, while the browser window was in the background.
- Blank or frozen web page, with no word to the player, when a game couldn't start or stopped with an error.
- Wrong advice in the web page's render-failure notice for browsers without WebGPU, among them Chrome on Linux, Apple systems before iOS 26 and macOS 26, and Android, and for Apple's browsers when they refuse the game a graphics device.
- Web platform calls incorrectly failing for good after one of them panicked.
- Native frames in Windows log and panic traces incorrectly named after the engine library's nearest export, for lack of its symbols beside it.
- Intermittent crash on Windows with some AMD graphics drivers when several demesnes started or stopped rendering at once.
- Mixed path separators on Windows in the list of outputs a tool run deletes after an earlier run died.
- System package installs on Debian and Ubuntu (`./tool.bat provision`) incorrectly installing each package's recommended packages too.
- Remote test runs (`build/test_remote.py`) incorrectly using the test image of the checkout the script is in, not the tested commit's own.
- Tool runs on Windows crashing, or recovering the wrong outputs after a dead run, in a checkout with non-ASCII file names.
- Web builds failing to link when the engine's path has a space in it (`library_webgpu_enum_tables.js: No such file or directory`).
- Builds failing after the engine's checkout moved (`wgpu-native-version must exist next to Cargo.toml`).
- `./tool.bat test-all` wrongly failing over Claude Code's session files in the checkout.
- UI boxes, borders and images between whole pixels drawn slightly out of place on GPUs that position vertices coarsely, such as Chrome's software renderer.
- Log records of one thread incorrectly delivered by another's engine call when several threads log at once, so that a throwing sink failed the wrong call.

## [0.0.1-dev] - 2026-12-12

### Added

- Standalone game projects (`project.xml`, `IUsergame`).
- Rendering: a WebGPU-style render API (`Buckminster.Rll`), a renderer over it (`Buckminster.Rhl`), and shaders and shader sets (`.shaderset`), with a notice on the web page saying why when rendering can't start (`.buckminster-notice`).
- Game content: a project's own files, read with plain file IO on every host and shipped by exports (`content/`, `Content.Directory`).
- CPU images, PNG decoding, and textures made from images (`Image<TPixel>`, `Rgba8`, `Buckminster.Format.Png.Read`, `Renderer.CreateTexture`).
- Web window events (`canvas.buckminster-window`).
- Mouse input, and queries for held keys and mouse buttons (`Window.MouseButton`, `Window.IsKeyHeld`, `Window.IsMouseButtonHeld`, `UiWindowInput.IsKeyHeld`).
- Keys report the character the layout types on them, for shortcuts that follow the layout, and the key releases a focus loss makes are marked as cancelled (`KeyEventData.Character`, `KeyEventData.ShortcutCode`, `KeyEventData.Cancelled`).
- Display scaling: each window's scale, windows sized in logical or physical pixels, and UI that follows the scale (`Window.Scale`, `WindowSizeUnit`, `UiWindowFit`).
- UI layout with named child slots, paint, drawing, themed looks, basic widgets and tooltips, size observers, and input with focus and keyboard or gamepad navigation (`Buckminster.Ui`, `NodeSlot`, `Theme`, `Widgets`, `UiInput`, `UiWindowInput`, `UserValue`, `Node.SizeChanged`).
- A reactive UI layer, building the UI from plain C# over the game's model (`Buckminster.Ui.Reactive`, `UiReactive`, `UiBuilder`, `UiModifiers`), with custom and composite widgets (`UiBuilder.Widget`).
- Text: shaping, line breaking and drawing, with a bundled default font (`Buckminster.Text`, `LayoutText`).
- Text input and IME on every host, with a text field and the text clipboard (`LayoutTextField`, `Window.TextInserted`, `Window.SetTextInput`, `Window.Clipboard`).
- Accessibility: UI semantics for screen readers, through AccessKit on desktop and an ARIA mirror on the web, and for tests that find nodes by role and name (`Node.Semantics`, `UiInput.SemanticsOf`, `UiInput.Perform`).
- Colors with HDR and wide-gamut range, and vector and rect types with arithmetic (`Color`, `Vector2F`, `Rect2F` and their siblings).
- Godot's value types, for porting Godot C# games, with conversions to the engine's own (`compat-godot`).
- Web build options for release, AOT and threads (`./tool.bat serve --release --aot --threads`).
- Release exports of a game for the web and desktop (`./tool.bat export`).
- Binding-facing and host-facing APIs (`Buckminster.Ffi`, `Buckminster.Host`, `buckminster_core::thread`, `buckminster_core::registry`), for modules and hosts built outside the engine.
- Binding generation for more Rust shapes (`buckminster_roots!`, `#[buckminster_descriptor]`, `#[buckminster_struct(extended)]`, `#[buckminster_trait]` in any module, out-buffers of mirrored structs, event records with variable-length data via `#[buckminster_struct(event, tail)]`, descriptors taken by other modules' exports).
- License notices for the engine and everything it ships, in every desktop build and web publish (`notices/`).
- Testing: deterministic frame stepping (`EngineScope.IterateWithElapsed`), GPU-, browser-, multithreaded- and CoreCLR-only fixtures (`[RequiresGpu]`, `[RequiresBrowser]`, `[RequiresMultithreading]`, `[RequiresCoreClr]`), the render tests and demo web page checked in the browser, and every engine demo smoke-run on desktop and the web.
- Tooling: help for every command, listing every value an argument takes and which this host can't (`./tool.bat --help`, `./tool.bat <command> --help`), automatic installation of missing system packages and toolchains (`./tool.bat provision`), remote test runs on ilmarinen (`build/test_remote.py`), running part of the test matrix (`./tool.bat test-all --target`, `--row`), the web build tested in Firefox as well as Chrome (`-firefox` rows, `BUCKMINSTER_FIREFOX`, `BUCKMINSTER_ALLOW_DESKTOP_INPUT`), code coverage of the engine's tests (`./tool.bat coverage`), a record of where each test-all run's time went, local or remote (`.timings/`), and recovery from killed or crashed builds, with tool runs in one checkout taking turns.

### Breaking

- The engine and its projects target .NET 11.
- Web builds need Chrome 137+, Firefox 131+, Safari 18.4+ or Node 24.
- Toolchains install into the checkout's `.tools/`, which `global.json` prefers (needs a .NET 10 or newer `dotnet`).
- The desktop host is a library, and the demo moved to `demo/usergame`.
- `Demesne::render` is replaced by `Demesne::state`.
- A demesne may only be used from the thread that created it (`Demesne`).
- `buckminster_last_error_message` takes a length out-param and passes embedded NULs through unescaped.
- `RenderSurface.Clear` is removed, and `RenderSurface.Configure` takes a `RenderSurfaceConfiguration`.
- Module types moved out of `Buckminster` into their topics' namespaces: `Buckminster.Rll`, `Buckminster.Os` and `Buckminster.Input`.
- `KeyEventData`'s constructor takes `character` and `cancelled`.
- `ModuleWindow.CreateWindow` takes the size's unit (`WindowSizeUnit`).
- `EventQueue::drain_into` returns its counts directly, and a record too big for the buffer stays queued with its header written (`EventDrainError` is removed).

### Improved

- Single-threaded web builds can use up to 4 GB of memory, up from 2 GB (`EmccMaximumHeapSize`).
- Binding generation refuses an export too wide for the wasm interpreter's native calls.
- `./tool.bat test-all` runs its sections concurrently.
- Faster `./tool.bat run` and `serve`, which build only the game rather than the whole engine, and faster web publishes in `serve` and `test-all`.
- Builds no longer rebuild everything after each commit: only an export records the commit in its assemblies.

### Fixed

- Every tool run needlessly relinking the desktop native library and copying it again into every build output, which made no-op builds slow.
- Desktop games left running with no window, logging an error every frame, when another X11 client destroyed their window.
- `./tool.bat test-all`'s windowed smoke crashing on systems without libxkbcommon-x11.
- wgpu-native missing from the build output when cargo's `build.build-dir` is set.
- Generated bindings broken by raw identifiers (`r#type`).
- Desktop window creation crashing on Windows.
- Desktop keys held through a focus loss on Wayland or macOS never released.
- Desktop keys already down when a window gained focus on X11 or Windows wrongly reported as pressed.
- Absolute build-machine source paths in C# log records and PDBs on Windows.
- Rust log records' and panic reports' source paths relative to `src/` rather than the repo root, unlike C#'s, and backslash-separated on Windows.
- Toolchain downloads failing certificate verification on Windows when Windows hadn't yet installed the server's root certificate.

## [0.0.0-dev] - 2026-12-01

### Added

- First release.
