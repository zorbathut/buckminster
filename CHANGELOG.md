# Changelog
All notable changes to this project will be documented in this file.

## [unreleased]

### Added

- Standalone game projects.
- Initial shader support.
- Improved object binding: value-returning methods, getters, internal methods, consumed parameters, `Option` and `&[Rid]` parameters, and parameter defaults, `[]` for slices among them.
- Initial render API: `RenderContext.Device`, and buffers, textures, samplers, shader modules, bind groups and their layouts, pipeline layouts, pipelines with depth testing and blending, command and pass encoders with indexed draws, and the queue with buffer and texture writes.
- `./tool.bat serve <project-dir> [port]` builds and serves a project's web page.
- The RHL (`Buckminster.Render`): `Renderer`, shader sets loaded from their compiled documents, materials, meshes with semantic-named vertex layouts, textures, samplers, drawables, and passes recording into the caller's encoder, with each draw's shader picked by the pass's `ModeRequest`.
- Shader sets: `.shaderset` files listing the shaders a kind of material chooses among by render mode, each with its stages' defines, modes and render state, with a tree's modes declared in `shadermodes.xml`. An `.hlsl` file a shader set names is compiled only into its sets, not into a `Shader<Stem>` class of its own.

- `IUsergame`, a project's code entry.
- `HostDesktop`, the desktop bootstrap a project's executable runs.
- `RenderContext.CreateSurface`, a render surface for a window.
- `RenderSurface.GetCurrentTexture` and `Present`, a surface's frame protocol.
- `EngineScope.IterateWithElapsed`, deterministic frame stepping for tests.
- `buckminster_roots!`, binding classes whose identity is the demesne, with creates and exports placed on them.
- `Demesne::state`, typed per-module state on a demesne.
- `#[buckminster_descriptor]`, nested in-only parameter structs that cross the FFI as one arena and bind as classes with defaults.
- `EngineValidationException`, for a call the graphics provider rejected.
- Call scopes (`scope = ...`) on object bindings and placed exports, which may reject a call after it ran.
- `./tool.bat provision local|user-wide`, choosing where missing toolchains install.
- Automatic installation for missing system packages.
- Node 24 provisioned when the one on `PATH` isn't Node 24.
- Browser tests run on a pinned Chrome for Testing that the tool installs.
- `TestTurn.Next`, for tests that wait on work completing across event-loop turns, and `[RequiresGpu]`, for fixtures that need a WebGPU device.
- `[RequiresBrowser]`, for test fixtures that need a browser page, which the Node wasm run leaves out.
- `./tool.bat test-all` runs the render tests, golden tests included, in the browser, and checks the demo's web page on screen.
- `build/test_remote.py` runs a `tool.bat` command, by default `test-all`, on an ilmarinen worker against a snapshot of the working tree or of a commit, with the server and private snapshot repository given as arguments.
- `./tool.bat provision --resolve <command>` installs everything a command needs without running it.
- `./tool.bat test-all` reruns a browser test page that aborted or hung with every JS exception traced, printing the exception behind the failure with its stack.
- `RenderQueue.WriteBuffer` takes a span of any unmanaged type, and `#[buckminster(bytes_of)]` marks a `&[u8]` parameter that bindings accept as any plain data.
- `RenderFrame`, a frame scope that acquires a surface's texture and view, gives the view's format, and presents and releases them.
- `Destroy` on command encoders, pass encoders and command buffers, abandoning them early.
- `IDisposable` on every generated class with a `Destroy`, the render classes among them.
- Errors for a surface frame destroyed before `Present` and for a presented frame's texture left alive.
- The binding-facing API (`Buckminster.Ffi` and each module's `Buckminster.<Module>.Ffi`): what generated bindings call and carry, public so any module's bindings can use it.
- The host-facing API (`Buckminster.Hosting`): `HostBoot`, `IHostPlatform`, the platform interfaces, and `NoCode`, for hosts built outside the engine, which boot-list `ModuleEvents` and `ModuleWindow` without wiring them.
- `Engine.Module<T>`, a module's peer lookup, and module dependencies named by interface.
- API doc pages of their own for the binding-facing and host-facing APIs.
- Web windows report resizes, focus changes and keys, as desktop windows do. A window's size is the size the page's CSS shows its canvas at (class `buckminster-window`), and a project's web page fills the viewport with it. A new window takes focus, and while it has focus the browser acts on no keys, F5 and Tab included.
- For Rust platform layers: `KeyCode::from_name`, a key code by its W3C `code` name; `ModifierKeysHeld`, which tracks held modifier keys to give a key event's modifier set once it has applied; and `EventQueue::poll`, a poll export's drain.

### Breaking

- The engine and its projects now target .NET 11.
- Web builds use exnref wasm exceptions, which need Chrome 137+, Firefox 131+, Safari 18.4+, or Node 24.
- Missing toolchains install into the checkout's `.tools/` rather than user-wide; existing user-wide installs are still found and used.
- `global.json` lists `.tools/dotnet` ahead of the system SDK (`sdk.paths`), so a bare `dotnet` and IDEs use a tool-installed SDK when there is one (needs a .NET 10 or newer `dotnet` host).
- The desktop host is a library rather than an executable; the demo game moved to `demo/usergame`.
- `Demesne::render` is replaced by `Demesne::state`.
- `RenderSurface.Clear` is removed; frames render through `GetCurrentTexture`, a render pass and `Present`.
- `RenderSurface.Configure` takes a `RenderSurfaceConfiguration`, and `RenderContext.CreateSurface` no longer configures the surface.
- `RenderSurface.PreferredFormat` is now always an sRGB-encoding format.
- Debug web builds link without DWARF debug info, keeping only function names; setting `WasmNativeDebugSymbols` to `true` in a project's `Project.props` keeps it.

### Fixed

- `./tool.bat test-all`'s windowed smoke crashing, rather than offering to install it, on systems without libxkbcommon-x11.
- Function names missing from wasm stack frames in published Debug web pages.
- Web builds failing to link on Windows, with emcc unable to find emdawnwebgpu's JS libraries at a path missing its backslashes.
- Surface permanently refusing new frames after its frame texture was destroyed before `Present`.
- wgpu-native library missing from the build output, failing the .NET build, when cargo's `build.build-dir` is configured.
- Generated bindings broken by a raw-identifier name (`r#type`), whose `r#` reached the C#.
- Web canvas surface creation intermittently aborting the page, its canvas selector read past its end.
- Browser test runs opening Chrome on the developer's desktop.

## [0.0.0-dev] - 2026-12-01

### Added

- First release.
