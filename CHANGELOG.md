# Changelog
All notable changes to this project will be documented in this file.

## [unreleased]

### Added

- Folders for a game's saves, device settings and caches, on every platform (`Storage`).
- Running projects on Android 13 and up, from Linux, on an emulator or a phone (`./tool.bat run --target android-emulator`, `android-device`).
- Exporting for Android 13 and up, from Linux, as an app bundle for Google Play or an APK; incomplete so far, for very early prototypes only (`./tool.bat export`, `android-bundle`, `android-apk`).
- A phone app's version and orientation, and on Android its icon (`<app>` in `project.xml`).
- Stating the license of a NuGet package whose own license information the build refuses (`<nugetLicenses>` in `project.xml`).
- Frames shown while a game loads, which tests waiting for its first frame pass over (`RenderFrame.PresentLoading`).
- A texture format's texel size (`RenderTextureFormat.TexelBytes`).
- Loading a game's textures, shaders, materials and meshes before its first frame, behind a loading picture (`ModuleStage.Renderer`, `StageSettings.LoadingPicture`), and with no GPU, for headless runs and tests, from any thread (`Renderer.WithoutGpu`, `Renderer.CanDraw`).
- A list of everything a renderer has loaded, with its size and the line that made it, what changed between two such lists, and an optional warning for what the garbage collector had to reclaim (`Renderer.Loaded`, `LoadedSnapshot`, `Renderer.OptionWarnCollected`).
- Materials that go with the texture they were made for (`Material.DisposeWith`).
- Modules whose start takes several frames, which the engine's readiness and a game's setup wait for (`IModuleStart`).
- Host-facing API for what a phone's game presents to its window through, for where a host puts a game's content and storage, and for putting an app in the background (`buckminster_rll::windowsurfaces`, `HostContent`, `HostStorage`, `IPlatformBackground`).
- Mip levels for textures, and separate filters for magnifying, minifying and going between mip levels (`Renderer.CreateTexture`, `Renderer.CreateSampler`, `RenderMipmapFilterMode`).
- Testing: a command that tests a project (`./tool.bat test-project`), a log sink that fails the test that logged an error, for a project's tests that run in parallel on one engine (`LogFailures`), and a storage of a test's own (`TemporaryStorage`).
- Tooling: the web build tested on a virtual Android device (`-android` rows, `./tool.bat provision --android-sdk`), and every project and the engine's Rust test suites on an Android emulator (`./tool.bat test-all --target android-emulator`).

### Breaking

- With the stage, `IUsergame.Started`, the scene trees added before it and the first tick wait for the GPU, and events may come before them: the window's, and `Engine.Lifecycle`'s `Suspended`, when a game has nothing loaded to save.
- Exporting as `web-release-aot-threads`, and `./tool.bat serve --threads`, need `--allow-unsafe-threads`, since a bug in .NET can crash threaded web builds at random.
- `Material.Set`, `SetTexture` and `SetSampler` refuse a disposed material.
- UI: every element is a kind of node, a subclass of `UiNode` (`Node` before), made with `new` in place of `UiRoot.CreateNode` and declaring its own slots, as in a scene. `UiStack`, `UiLabel`, `UiCheckBox` and the rest replace `Layout` and its `LayoutStack`, `LayoutText`, `LayoutCheck` and so on; `Widgets.Button` and `Widgets.RadioGroup` set up a container they're given; `UiRoot.AddLayer` takes the layer's root node; `Slot` replaces `NodeSlot`; `AllChildren`, `Children(slot)` and `Reorder` replace `Children`, `ChildrenIn(slot)` and `Move`; `NodeId` is gone.
- UI: islands, containers, tooltip content and custom widgets' create functions make their nodes with `new` and get no `UiRoot`, and the reactive layer's `UiNode` is `UiLeaf`.
- UI: a widget's own style and text size are named apart from its node's (`UiLabel.LabelStyle`, `UiTextField.FieldStyle`, `FontSize`, `PartsStyle` on the value widgets and scroll views).
- Scenes: `Slot` and `SlotDeclaration` are in namespace `Buckminster`, `Node.DeclareSlots` takes a `SlotDeclarations<Node>`, `Node.Slots` is a property worked out once per node, and `Node.Children` is a live view, no longer a copy.
- Rust: `buckminster_windowing::phone::PhoneApp` takes the host's own ids for keys and mouse buttons as type parameters, beside a finger's.
- A project's tests no longer get an engine started and stopped around each one, or a check on what their async tests use; a suite that relied on the first adds `[assembly: Buckminster.Tests.EngineScopeAfterEachTest]`.

### Improved

- A UI frame in which nothing changed allocates nothing.
- An app that the tools run in the iOS Simulator has (dev) after its name.
- Browsers that can't run threaded web games because of a WebKit bug, Safari 26.2 among them, say so and how to update.
- The coverage report (`./tool.bat coverage`) is of what Linux desktop can test, the desktop host included, with other platforms' hosts listed apart.
- A disposed `Renderer` releases every texture, material, mesh, sampler and depth target still loaded.
- Low-level GPU objects left alive when their demesne is destroyed are reported as a logged warning.
- A Linux system without libicu, which .NET needs, is reported as a game starts instead of when it first uses a culture.

### Fixed

- Exported Linux games failing to start on systems older than the machine that exported them.
- UTF-16 license texts garbled in a game's notices.
- Projects in a folder reached through a symlink refused by `./tool.bat export` and `serve` with misleading errors.
- Exports incorrectly refused over build paths inside NuGet packages, as on GitHub's runners.
- A crash in the renderer after it refused to make a sampler or depth target.
- In the iOS Simulator, a suspension and return incorrectly reported to a game whose app was hidden before its first frame.
- Game time incorrectly jumping ahead by up to 8 ticks right after a slow start.
- UI materials not released until the garbage collector ran, when the image they drew was disposed.
- Textures garbled, with no error, when given more texel data than their size and format take.
- Leaked GPU texture when `Renderer.CreateTexture` refused its texels.
- Testing: a logged error lost when the match given to `EngineScope.Expect` throws on it.

## [0.0.2-dev] - 2026-12-29

### Added

- A scenegraph whose trees clone, save and checksum, with a random stream per tree, overlap-reporting areas, and 2D drawing: sprites, flat rects and a camera (`scene` and `scene-render` packages, `SceneTree`, `Buckminster.Scene.Node`, `Area2D`, `Sprite2D`, `ColorRect`, `Camera2D`).
- The stage: a project's game shell, with or without code, which ticks its scene trees with a snapshot of the input and owns the main window, drawn into through layers (`stage` package, `ModuleStage`, `IStageLayer`, `SceneTrees`, `InputFrame`, `SimLockout`).
- Gamepad input, with or without code (`gamepad` package, `ModuleGamepad`, `Gamepad`).
- Touch input, and the part of a window that a phone's notch or system bars leave clear, on the web and in the iOS Simulator (`Window.Touch`, `InputFrame.Touches`, `UiWindowInput.UnusedTouch`, `Window.SafeArea`, `InputFrame.SafeArea`).
- Suspending the game while its web page or phone app is hidden (`Engine.IsSuspended`).
- Running projects in the iOS Simulator (`./tool.bat run --target ios-simulator`).
- More desktop platforms: running on macOS (Apple silicon), without desktop exports yet, and building, testing and exporting on ARM64 Linux and Windows (`linux-arm64`, `windows-arm64`).
- Serializing, cloning and checksumming game state with Dec (`dec` package).
- Setup and teardown for a game's code entry, and access to the modules its packages start (`IUsergame.Started`, `IUsergame.Stopping`, `UsergameContext.PackageModules`).
- UI scaling and placement: design-resolution fits for a window's UI or any other surface, a player-set UI size, zoom for any part of a UI, and UI roots placed anywhere on their surface (`UiWindowFit.Policy`, `UiWindowFit.UserScale`, `FitResult`, `Node.Zoom`, `UiRoot.Origin`).
- Math: a 2D affine transform, length and normalization for float vectors, and random streams restored from their state (`Transform2F`, `Vector2F.Length`, `Vector2F.Normalized`, `RngStream.FromState`).
- Scissor rects for render passes (`RenderPassEncoder.SetScissorRect`, `Pass.SetScissor`).
- Build types for running a game, from everything optimized to everything debuggable, with the game or the engine debuggable in between (`./tool.bat run --configuration`).
- GPU validation: the graphics backend's own checks of a game's GPU use (`--gpu-validation`, `BUCKMINSTER_GPU_VALIDATION`).
- License notices for a game's own third-party files, from the license files kept beside them (`notices/game.txt`).
- Opt-ins for the API outside a game's usual reach: experimental features, and the binding- and host-facing APIs (`<experimental>` and `<audiences>` in `project.xml`).
- Host-facing API for platforms that call the engine for each frame, and for phones (`HostFrames`, `HostPhone`, `render_surface_window_release`).
- A flag on log records that no engine call of the receiving thread logged, such as a graphics driver's (`LogRecord.IsBackground`).
- Lock-order checking for Rust locks (`buckminster_core::lock`, `lock_class!`).
- Testing: offscreen render surfaces for a project's own tests (`ModulePlatformFakeRendering`), a game's boot list composed as the host composes it (`UsergameBoot`), and GPU validation by default in `./tool.bat test` and `test-all`.
- Tooling: building and testing on macOS, the web build tested in Safari (`-safari` rows), the engine's test suites in the iOS Simulator (`./tool.bat test-all --target ios-simulator`), a choice of where missing tools install, in the checkout, user-wide or through the system's package manager (`./tool.bat provision local|user|system`, `--local`, `--user`, `--system`, `BUCKMINSTER_INSTALL_SCOPE`), and a check that no draft text is left in the engine or its demos (`./tool.bat placeholders`).

### Breaking

- Project files, shader sets and shader modes are format 2, with every value a child element (`project.xml`, `.shaderset`, `shadermodes.xml`); format-1 files are refused.
- `IUsergame.Modules` is `IUsergame.Compose`, and `UsergameContext`'s constructor takes the project's package modules.
- A project with no code opens a window only when it lists the `stage` package, and one with neither code nor packages is refused; `NoCode` and `IHostPlatform.NoCodeModule` are gone.
- A headless run (`--headless`) boots every package module and windowing's `ModuleWindow`; a game tells it apart by `ModuleWindow.CanCreateWindows`.
- The binding- and host-facing APIs (`Buckminster.Ffi`, `<namespace>.Ffi`, `Buckminster.Host`, tagged `ApiAudience`) are out of a project's reach unless it opts into their audience (`<audiences>` in `project.xml`); a project's tests reach the host-facing API either way.
- A project's library can't reference an engine csproj itself: it lists the packages it uses in `project.xml` (`<packages>`). None of a project's csprojs can import `src/WasmLink.props` or `src/NativeDesktop.props`, or be named `Buckminster.Tests` or `Buckminster.Tests.*`.
- A project whose tree holds a license file that can't ship (empty, not text, or crediting nothing in `content/`) or a text file named almost like one (`MyLicense.txt`) no longer builds.
- `LifecycleEvent` no longer has `FocusGained` and `FocusLost`: focus is each window's (`Window.FocusChanged`).
- A non-modifier key held while Meta (Command, the Windows key, Super) goes down and up comes up as Meta does, cancelled (`KeyEventData.Cancelled`), on every platform, and its later repeats and release are dropped.
- A UI root's content beyond its size (`UiRoot.SurfaceSize`), such as an unclamped popup, is cut off: it no longer draws or takes input. A root smaller than its target draws without a warning.
- `UiWindowFit` writes `UiRoot.SafeArea`, replacing one a game set on a root it fits.
- Web games' windows keep touches to themselves (`touch-action: none`), so a finger on one doesn't scroll or zoom the page, and the page runs under a phone's notch (`viewport-fit=cover`, `Window.SafeArea`).
- `EngineConfig.LogBufferCapacity` counts the waiting log records of each thread separately, in place of all threads' together.
- A log sink that throws still gets the rest of the call's records before the call throws, as an `AggregateException` if the sink threw several times.
- Linux rendering needs a Vulkan driver, since OpenGL is never used: a machine without one fails render initialization, and one whose only Vulkan driver is software renders on the CPU.
- Hosts: `HostBoot.Start`, `HostDesktop.Run` and `HostWeb.Start` take the project's package modules, and `HostBoot.Start` a platform for every run (`HostHeadlessPlatform` for a headless one). `HostWeb.Start`'s task lasts until the engine shuts down, and fails with an exception a frame throws. `Engine.NotifyLifecycle` is gone: a host pushes an `EventLifecycle` record.
- Platforms: `IPlatformWindowing` has `CanCreateWindows`, and `NativeWindowCreated` takes the window's safe area.
- Referencing `Buckminster.Core` no longer ships the desktop native library: a desktop executable built outside the tooling imports `src/NativeDesktop.props` for it.
- Rust: `RootRegistry::new` takes the kind's lock classes, `RidAllocator::leaks` is `RidAllocator::live`, `WindowMetrics::created` takes the window's safe area, `KeyTracker::key` takes whether the key is a modifier, and `buckminster_host_web`'s `WebFrames` is `buckminster_core::frames::FrameCallback`.
- Rust: `byte_index` and `utf16_index` moved from `buckminster_text::editing` to `buckminster_general::unicode`, and `grapheme_lengths` is gone from the public API.
- The FFI macros take an item's API audience by name (`audience = "game"`) in place of the `public` flag.
- Testing: `RunnerWasm` is `RunnerInProcess`.
- Tooling: `./tool.bat provision user-wide` is `./tool.bat provision user`, the `build-rust-wasm-threads` build target is `build-rust-wasm-threads-release`, and the `build-rust-export`, `build-rust-wasm-export` and `build-rust-wasm-export-threads` targets are gone, since `./tool.bat export` builds an export's native library itself.

### Improved

- Exports link only the native code of the packages a project uses (`project.xml`), and their license notices list only what they ship.
- Exported games have integer overflow checks and the engine's Rust assertions on, as development builds do.
- Faster Rust: third-party libraries run optimized in development builds, and the engine's own code in release web builds (`./tool.bat serve --release`).
- Shader builds fail on WGSL that pipeline creation would refuse, and warn about HLSL whose desktop Vulkan translation is SPIR-V Vulkan forbids, though drivers accept it (gfx-rs/wgpu#7696).
- The log names the modules a game started with, and native stack traces leave out the `log` crate's own frames and std's thread start.
- Testing: the software Vulkan driver that GPU-less tests render on (lavapipe) installs without a system package or admin rights (`BUCKMINSTER_SOFTWARE_VULKAN=pinned` skips a system one).
- Tooling: web builds and `./tool.bat api` no longer build the desktop native library, and `./tool.bat test-all --row` runs the named rows this host can run and reports the rest NOT RUN, rather than refusing the whole run.

### Fixed

- Blank or frozen web page, with no word to the player, when a game couldn't start or stopped with an error.
- Wrong advice in the web page's render-failure notice for browsers without WebGPU, among them Chrome on Linux, Apple systems before iOS 26 and macOS 26, and Android, and for Apple's browsers when they refuse the game a graphics device.
- Threaded web builds (`--threads`) intermittently hanging in Safari.
- Threaded web builds (`--threads`) hanging when many threads or thread-pool tasks ran at once.
- Web platform calls incorrectly failing for good after one of them panicked.
- Web windows incorrectly keeping their focus, and their held keys and mouse buttons, while the browser window was in the background.
- Web windows of threaded builds (`--threads`) opened under a still mouse pointer sometimes incorrectly treating the mouse as outside, dropping its moves, until it left and came back.
- Mouse Back and Forward buttons in web builds incorrectly never pressing in Firefox on Linux when pressed alone.
- Keys released while Command was held in macOS browsers incorrectly staying held until pressed again.
- Keys pressed right after a desktop window gained focus on X11 incorrectly lost, press and release both.
- Desktop windows on Wayland intermittently logging a spurious warning ("Received an event for non-existence source") when a repeating key was released, another pressed, or focus moved.
- Intermittent crash on Windows with some AMD graphics drivers when several demesnes started or stopped rendering at once.
- wgpu-native's own warnings and errors on desktop incorrectly dropped instead of logged.
- Log records of one thread incorrectly delivered by another's engine call when several threads logged at once.
- Shader entry points whose HLSL name ends in a digit (`vs2`) incorrectly not found at run time.
- UI boxes, borders and images between whole pixels drawn slightly out of place on some GPUs, and in Chrome's software renderer.
- Native frames in Windows log and panic traces incorrectly named after the engine library's nearest export.
- Web builds failing to link when the engine's path has a space in it (`library_webgpu_enum_tables.js: No such file or directory`).
- Builds failing after the engine's checkout moved (`wgpu-native-version must exist next to Cargo.toml`).
- Exports into another project's build output, or through a link into the tool's own, incorrectly allowed, where the recovery after a crashed run can delete them.
- Tool runs on Windows garbling, refusing or crashing over non-ASCII paths and file names (`C:\Users\José`), and recovering the wrong outputs after a dead run.
- The tool's recovery after a crashed run incorrectly failing on Windows when cargo's build dir is on another drive than the checkout.
- Toolchain installs on Windows intermittently failing when another program still held the downloaded installer (`WinError 32`).
- System package installs on Debian and Ubuntu (`./tool.bat provision`) incorrectly installing each package's recommended packages too.
- `./tool.bat test-all` incorrectly failing to start on Python 3.11.
- `./tool.bat test-all` wrongly failing over Claude Code's session files in the checkout.
- Remote test runs (`build/test_remote.py`) incorrectly using the test image of the checkout the script is in, not the tested commit's own.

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
