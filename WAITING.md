# Waiting

Workarounds and fixes that wait on something outside this repo: an upstream merge, a release, a toolchain change. Each entry names what it waits on, how to check, and what to undo once it lands. Go over the list monthly and resolve whatever can be resolved.

This is not PLAN.md's "Consciously deferred" list, which holds work we chose to postpone. An entry belongs here only when something someone else does would let us remove code or a pin, or give us a capability we can't build ourselves. Add one whenever a workaround goes in for an upstream bug, and remove it in the commit that removes the workaround.

Entries are grouped by the project they wait on. A new one goes in its project's group.

## .NET

### .NET 12: try the engine on its previews

- **Since:** 2026-12-30.
- **Waiting on:** the first .NET 12 preview, expected around February 2027 if .NET keeps to its usual schedule, for a release that November. Web builds are meant to move from Mono to CoreCLR in it (".NET on the web runs on Mono, not CoreCLR"), which would leave Mono's bugs behind, the threaded ones here among them, and may bring new ones. Trying it early leaves time to report what's broken and have it fixed before the release.
- **Check:** whether [dotnet/core's release notes](https://github.com/dotnet/core/tree/main/release-notes) have a `12.0` folder with a preview in it.
- **Then:** on a branch, move the engine to the preview (`global.json`, the target frameworks) and run test-all on every platform. The desktop can be tried at once. For the web, first find out whether that preview has CoreCLR's browser packs and whether they do threads; if not, try again with each later preview. Once they do, run the "Check" of every entry here about Mono or .NET's threaded wasm runtime, and load the threaded build many times over, since the worst of those bugs crash at random. Report what fails to dotnet/runtime. Dev stays on .NET 11 until the release. Remove this entry once the engine has moved.

### .NET on the web runs on Mono, not CoreCLR

- **Since:** the M2 wasm skeleton; recorded 2026-12-11.
- **Waiting on:** CoreCLR WebAssembly runtime packs shipping in a .NET release, tracked by [dotnet/runtime#134337](https://github.com/dotnet/runtime/issues/134337) ("Run WebAssembly applications using CoreCLR", milestone 12.0.0: R2R by default in Release, CoreCLR's interpreter otherwise). Until then Mono's `browser-wasm` pack is the only web runtime, so the web build sets `UseMonoRuntime=true` (`src/WasmLink.props`) while desktop runs CoreCLR.
- **Check:** whether a .NET preview ships `Microsoft.NETCore.App.Runtime.browser-wasm` packs (not `.Mono.`) and the epic's SDK items are done.
- **Then:** a migration, not a deletion, planned when it lands. The Mono-specific machinery to revisit: the m2n trampoline checker (`tools/lib/wasmnative.py`), ffigen's 12-argument-slot limit (Mono's interpreter), the AOT web variants (R2R plus interpreter instead), the AOT variant-identity check, `ManagedStackTrace`'s AOT frame handling, and the export's names-section strip, which hooks Mono's link. It also puts web and desktop on one runtime (Hosts behave alike).

### A 64-bit web build (wasm memory64)

- **Since:** 2026-12-11.
- **Waiting on:** a .NET browser-wasm64 runtime, tracked by [dotnet/runtime#94108](https://github.com/dotnet/runtime/issues/94108) ("Memory64 support", milestone 12.0.0 since 2026-11-19, CoreCLR only, so it also waits on the entry above). The other layers are workable: Emscripten has `-sMEMORY64`, emdawnwebgpu handles it, and Rust's `wasm64-unknown-emscripten` (tier 3) needs a rustc newer than the pinned one plus `-Zbuild-std`. Browsers: Chrome 133+ and Firefox 134+; not Safari ([WebKit 300538](https://bugs.webkit.org/show_bug.cgi?id=300538)) or 32-bit Android Chrome.
- **Check:** whether a .NET preview ships a `browser-wasm64` runtime pack.
- **Then:** weigh a `web-64` variant (webvariant.py), which buys only a heap past 4 GB at a cost of explicit bounds checks (10% to over 100% slower per SpiderMonkey). Our own 32-bit assumptions to fix then: ffigen's slot counting of pointers on wasm32, `ModulePlatformWeb.cs`'s pthread pointer passed as a JS double, and the `wasm32-unknown-emscripten` triple hardcoded across the tools.

### .NET's threaded wasm runtime: finalizable objects made while another thread allocates corrupt the heap

- **Since:** 2026-12-30.
- **Waiting on:** a .NET 11 release that fixes dotnet/runtime#137903. In a threaded web build, a thread that allocates objects that need finalizing (a class with a finalizer, `WeakReference`) while another thread allocates anything at all corrupts the managed heap, and the page soon dies in a way that says little: a null or out-of-bounds function call, a Mono assertion, or silence. By the issue's few runs even one thread alone isn't quite safe. In our AOT build, eight threads making 8,000 such objects each killed all 46 pages that ran it. `GC.SuppressFinalize`, which every Dispose of such an object calls, changes the same table (`sgen-fin-weak-hash.c`), so disposing them on several threads should be as unsafe; read in the source, not tried.
- **What it costs:** any threaded web game that makes such objects while more than one of its threads runs C#. The RHL's textures, samplers, materials, meshes and depth targets are such objects, whichever kind of renderer makes them, and so are some of .NET's own. The engine has no workaround but the single-threaded web build. `OneRenderer_ServesManyThreadsAtOnce`, `DisposedWhileAnotherThreadLoads_LeavesNothingAlive` and `ReleasedAndClosedAtOnce_ReleasesEachOnce` skip themselves in a browser.
- **What we do meanwhile:** `./tool.bat export` refuses `web-release-aot-threads`, and `serve` refuses `--threads`, unless `--allow-unsafe-threads` is given (`tools/lib/webthreads.py`). Test-all still tests the engine built that way, though not the export.
- **Check:** whether dotnet/runtime#137903 is closed and the fix is in the .NET we pin; then the issue's repro, published with AOT on that .NET, survives 20 page loads with `threads=2&pool=16` in both its `finalizable` and `weakref` modes (without `pool`, .NET 11 hangs for another reason, dotnet/runtime#136492); then remove the skips from those tests (`RendererWithoutGpuTests.cs` and `LoadedEntriesTests.cs` in `src/rhl/tests/cs`) and run `./tool.bat test-all --row cs-wasm-browser-release-aot-threads` a dozen times, since the crash comes in under half the runs of the whole suite.
- **Then:** leave the skips out, and remove `tools/lib/webthreads.py`, its test, `export.check_threads` with its call and tests, and `serve`'s check, and what README.md (the export table and the `serve` command), ARCHITECTURE.md's export targets and docs/wasm-toolchain.md's "Web build variants" say of them, and the flag from BUCKMINSTERWEB001's text in `src/WasmLink.props`, and the flag from the command in "The threaded web build rebuilds Rust's std on stable".

### .NET's threaded wasm runtime: a thread given a booting worker never starts

- **Since:** 2026-12-28.
- **Waiting on:** a .NET 11 release that fixes dotnet/runtime#136492 and the .NET 11 half of dotnet/runtime#133984, whose other half is a .NET 10 lock bug. Both are on the milestone "Future", and main no longer has Mono's browser runtime, so a fix ships only in .NET 11 servicing. Once at most one Web Worker of the pool is free, .NET makes another and gives the next thread to that one, though a loaded one is free, because it looks for `worker.loaded`, which emscripten no longer sets. A worker drops what is posted to it before its script has installed its handler, so the thread never starts, and whoever waits for it hangs with nothing logged. A `Parallel.For` or a burst of `Task.Run` did it on every try on machines with 12 cores or more.
- **What we do meanwhile:** `holdMessagesUntilLoaded` in `src/host-web/js/library_buckminster_host_web.js` holds a worker's messages until it has loaded, then marks it `loaded`.
- **Check:** with the call to `holdMessagesUntilLoaded` removed, `./tool.bat test-all --row cs-wasm-browser-release-aot-threads --row cs-wasm-browser-firefox-release-aot-threads` passes `WebThreadTests` on a newer .NET 11 SDK. Today both its tests fail every time. The issues being closed isn't enough: fixing only the choice of worker would close the first, and a thread past the pool would still hang.
- **Then:** remove `holdMessagesUntilLoaded`, its call and its two mentions in that library's header, and the sentences about it in docs/wasm-toolchain.md ("The threaded runtime's settings" and checklist step 8) and in `Buckminster.Host.Web.lib.module.js`. Keep the tests. Keep `pthreadPoolUnusedSize` at 1 unless `getNewWorker` also stops leaving a worker it hands out in the pool.

### .NET's threaded wasm runtime: catching on a new thread can abort the page

- **Since:** 2026-12-27.
- **Waiting on:** a .NET 11 release that fixes dotnet/runtime#138322. An AOT-compiled web build runs a method's catch block in Mono's interpreter, and `interp_set_resume_state` (`src/mono/mono/mini/interp/interp.c`) asserts that the thread has an interpreter context, which it gets only by running something interpreted first. On a thread that has run only AOT code, the first exception caught in AOT code aborts the whole page.
- **What it costs:** any threaded AOT web game that catches on a thread it started. The engine has no workaround: the one the issue gives, calling a `DynamicMethod` on each thread first, has to run on the game's own threads. Our tests catch on the test's own thread, which has a context.
- **Check:** whether dotnet/runtime#138322 is closed and the fix is in the .NET we pin; then, in `AThrowingSink_FailsOnlyTheThreadThatLogged` (`src/core/tests/cs/LogPipelineTests.cs`), run "bad" on the task and "good" on the test's thread, and run `./tool.bat test-all --row cs-wasm-browser-release-aot-threads`. Today the page aborts with an assertion at interp.c.
- **Then:** run both loops in that test on tasks and drop its comment, and drop the last sentence of the one on `DisposedWhileAnotherThreadLoads_LeavesNothingAlive` (`src/rhl/tests/cs/RendererWithoutGpuTests.cs`).

### .NET's threaded wasm runtime: a thread whose pthread lies past 2 GB can't register

- **Since:** 2026-12-11.
- **Waiting on:** a .NET 11 release whose threaded browser runtime reads the pthread address its `mono_wasm_pthread_on_pthread_registered`, `_attached` and `_unregistered` imports receive as unsigned (`src/mono/browser/runtime/pthreads/worker-thread.ts` in dotnet/runtime's release/11.0). Under a heap cap past 2 GB, emscripten reads `pthread_self()`'s result unsigned while the import gets it signed, so a thread started once the heap has grown past 2 GB dies asserting `expected monoThreadInfo to be set already when registering`. dotnet/runtime#121221 fixed the same class elsewhere but not in pthreads. Reported as dotnet/runtime#139113, with the fix proposed for release/11.0 in dotnet/runtime#139114 (main no longer has Mono's browser runtime, so the fix ships only in .NET 11 servicing).
- **Check:** whether dotnet/runtime#139114 has merged and shipped in a .NET 11 servicing release; then raise the threaded cap to 4 GB (drop the threads default in `src/WasmLink.props`), add the ballast probe (nine 256 MB `NativeMemory.Alloc` chunks held in a static at the start of `RunTests` in `src/test-wasm/cs/Program.cs`, so the threads tests start later land past 2 GB), and run `./tool.bat test-all --row cs-wasm-browser-release-aot-threads` on a newer .NET 11 SDK. It passes once fixed; today every thread started after the ballast dies with the assert.
- **Then:**
  1. Drop the threads default from `src/WasmLink.props`, so every variant gets 4 GB.
  2. Drop `ENGINE_HEAP_MAXIMUM_THREADED` and `engine_heap_maximum` from `tools/lib/wasmnative.py`, checking every publish against `ENGINE_HEAP_MAXIMUM`, and their tests.
  3. Drop the threads sentences from docs/wasm-toolchain.md "The heap's cap", and widen the CHANGELOG entry from single-threaded to all web builds.

### Mono wasm AOT: a generic element-equality loop traps

- **Since:** 2026-12-09 (M18).
- **Waiting on:** a .NET fix for Mono's wasm AOT, which traps with "function signature mismatch" in the dropdown's `SameAsShown` (`UiDropdown<int>`) when it compared options in a loop over `EqualityComparer<DropdownOption<T>>.Default.Equals` (release-aot cells, and a hang in release-aot-threads). Not yet reported upstream: it needs a minimal repro first, which nobody has made.
- **Check:** restore the loop (`value[i]` against `options[i]` through `EqualityComparer<DropdownOption<T>>.Default`) and run the `cs-wasm-node-release-aot` cell on a newer .NET 11 SDK.
- **Then:** let `SameAsShown` in `src/ui/cs/UiDropdown.cs` compare any `IReadOnlyList` in place, dropping the array and `List` cases and the comment pointing here.

## Browsers in general

### Browsers shipping WebGPU: the render-failure notice's advice

- **Since:** 2026-12-12 (the owner chose pointing players at browsers that have WebGPU over a WebGL2 backend).
- **Waiting on:** browsers shipping WebGPU where they don't yet. As of 2026-12-12 these are Firefox on Linux, on Intel Macs and on Android; Chrome on Linux for graphics cards other than Intel Gen12+ and NVIDIA (on Wayland, driver 535.183.01+); and Chrome on Android before 12, or on GPUs its blocklist rejects.
- **Check:** the [gpuweb Implementation Status](https://github.com/gpuweb/gpuweb/wiki/Implementation-Status) page, against what `diagnoseRenderFailure` in `src/host-web/cs/host.js` assumes (its comments carry the versions they were true of).
- **Then:** for each newly shipped case, drop the branch or step that sends players elsewhere (`firefox-pref`, `firefox-android`, `chrome-flag`, `android-device`), update the `api-missing` advice that lists who runs it, and the tests' cases in `src/test-wasm/tests/cs/WebNoticeTests.cs`.

### macOS browsers: no keyup under Command

- **Since:** 2026-12-13 (the Command key-up fix).
- **Waiting on:** macOS browsers sending the keyup of a key let go while Command is down. Safari 27.2 sends none (probed through WebDriver Actions: Cmd down, K down, K up, Cmd up gives no keyup for K, nor does K down, Cmd down, K up, Cmd up), and Chrome and Firefox on macOS are reported to behave the same. So `buckminster_windowing::keys::KeyTracker` releases every non-modifier key still held, cancelled, when Meta leaves the modifier set, on every host, which costs a key held across a Command or Super tap its hold.
- **Check:** the Safari page smoke (`cs-web-page-logs-safari`) logs `key KeyK up char=k modifiers=Meta` for its Command step instead of the cancelled release (`windowsmoke.Step.expect_losing`), and the same holds in Chrome and Firefox on a Mac.
- **Then:** with the owner, since the rule is in the public key contract (`EventKey`, `KeyEventData`): drop it from `KeyTracker::key` and the contract docs, and `expect_losing` and `Browser.loses_releases_under_command` with it.

### WebDriver BiDi: no IME composition

- **Since:** 2026-12-10 (Firefox in test-all).
- **Waiting on:** WebDriver BiDi gaining a way to drive an input method's composition, which Firefox would then implement. Its `input` module sends keys and pointers only, and Firefox no longer speaks CDP, whose `Input.imeSetComposition` drives Chrome's.
- **Check:** the BiDi spec's `input` module (https://w3c.github.io/webdriver-bidi/), and Firefox's support for it.
- **Then:** implement `ime_compose`/`ime_commit` in `tools/lib/wasmbrowserfirefox.py`, set `ime=True` on `browsers.FIREFOX`, and drop the skip in `websmoke._drive_text` if no browser is left without it.

### WebDriver BiDi: no pause on caught exceptions

- **Since:** 2026-12-10 (Firefox in test-all).
- **Waiting on:** WebDriver BiDi gaining debugger events (pause on exceptions, caught ones included), which Firefox would then implement. Without them, a Firefox browser row that hangs or aborts gets no traced rerun naming the exception a catch swallowed.
- **Check:** the BiDi spec (https://w3c.github.io/webdriver-bidi/) for a debugger or exception-pause module, and Firefox's support for it.
- **Then:** collect them in `tools/lib/wasmbrowserfirefox.py` (its page's `caught`), and give `browsers.FIREFOX` a `trace_opener` that turns it on.

## Chromium, Dawn and Android

### Chrome for Testing: no ARM64 Windows build

- **Since:** 2026-12-27 (ARM64 Windows).
- **Waiting on:** Google publishing Chrome for Testing for ARM64 Windows. It has linux-arm64 and mac-arm64, but only win32 and win64 for Windows, though Chrome itself ships for ARM64 there.
- **Check:** whether `https://googlechromelabs.github.io/chrome-for-testing/last-known-good-versions-with-downloads.json` lists a `win-arm64` Chrome.
- **What we do meanwhile:** provisioning Chrome on ARM64 Windows is refused, naming the override. No row needs it: none runs Chrome on Windows until its driver has a Windows channel. If that lands first, the choice is the x64 build under emulation or no Chrome rows there.
- **Then:** add the asset to `toolchains.CHROME` and drop the exception from `toolchains_test.py`'s table test.

### Android: WebGPU only in Chromium's desktop build

- **Since:** 2026-12-27 (Android in test-all).
- **Waiting on:** Chromium building Dawn, its WebGPU, for x86 phones, or releasing its desktop build for Android. Its phone browser for x86 leaves Dawn out (`use_dawn` in `ui/gl/features.gni`, on main and in Chrome 133), and its ARM build crashes in the emulator's ARM translation. So the Android row runs a continuous, unreleased build of the desktop one (`toolchains.CHROMIUM_ANDROID`), with WebGPU and Vulkan forced on and the GPU watchdog off (`wasmbrowserandroid._FLAGS`): with the watchdog on, the GPU process was killed as hung in 3 of 64 loads on GitHub's runner, taking the page's graphics device with it; off, in none of 40.
- **Check:** `use_dawn` in Chromium's `ui/gl/features.gni` no longer leaves out x86 Android, or a phone Chrome on the emulator returns an adapter from `navigator.gpu.requestAdapter()`.
- **Then:** move the row to the phone browser, from a released build if there is one, and drop each of those flags that 20 loads in a row do without.

### Android emulator: Vulkan from two threads

- **Since:** 2026-12-28 (Android in test-all).
- **Waiting on:** Google fixing a deadlock in the emulator's Vulkan driver (`vulkan.ranchu.so`, in the system image) when two threads of a process use it: one, in `vkQueueSubmit`, waits for the emulator to answer its `vkQueueWaitIdle`, while the other, destroying a framebuffer, buffer or image view, waits for a lock in the driver, and neither ever goes on. Chromium draws from two threads (DrDc), so `wasmbrowserandroid._FLAGS` turns the second off (`--disable-features=EnableDrDc`): with it on, the page stopped drawing for good in 7 of 180 loads on GitHub's runner, each stuck in just that way; off, in none of 180. The engine's Rust tests got stuck too, eight at a time, so `_rust_android_emulator` (`tools/test-all.py`) runs them one at a time.
- **Check:** when `androidsdk.SYSTEM_IMAGE` or the emulator is updated, 180 loads on GitHub's runner without the flag, each watched for 12 seconds, all go on drawing. 20 loads would miss it about half the time. For the Rust tests, take `--test-threads=1` out of `_rust_android_emulator` and run `./tool.bat test-all --row project-android-usergame --row rust-android-emulator` there several times: without it they got stuck on the first or second try.
- **Then:** drop both. Until then a game drawing from several demesnes on an emulator may hang where a phone wouldn't.

### emdawnwebgpu: the canvas selector is read as a C string

- **Since:** 2026-12-04 (M8).
- **Waiting on:** Dawn CL [368435](https://dawn-review.googlesource.com/c/dawn/+/368435), "[emdawnwebgpu] Read the canvas selector with its string view's length", to merge, and then on an emdawnwebgpu release that contains it. The commit is also on the `emdawnwebgpu-canvas-selector-length` branch of the `zorbathut/dawn` fork (`../dawn`).
- **Check:** the CL's status, then the releases after the pinned `_EMDAWNWEBGPU_TAG` in `tools/lib/toolchains.py`.
- **Then:**
  1. Bump the pin, running docs/wasm-toolchain.md's re-verification checklist.
  2. Change `SurfaceSource::Canvas` in `src/rll/rust/surface.rs` back to a plain length-bounded string with no `CString`.
  3. Drop the "emdawnwebgpu reads a canvas selector as a C string" note in docs/wasm-toolchain.md.

## Firefox

### Firefox on Linux: WebGPU behind a pref

- **Since:** 2026-12-10 (Firefox in test-all).
- **Waiting on:** Firefox shipping WebGPU on Linux. Release 161 ships it on Windows and Apple-silicon Macs only; on Linux `navigator.gpu` is absent until `dom.webgpu.enabled` is set.
- **Check:** run a Firefox browser row on Linux with the pref left out of `tools/lib/wasmbrowserfirefox.py`'s `_PREFS`; the C# suite's `[RequiresGpu]` fixtures fail there while the pref is still needed.
- **Then:** drop `dom.webgpu.enabled` from `_PREFS`, and the sentence about it from that module's docstring.

### Firefox on Linux: Back and Forward missing from `buttons`

- **Since:** 2026-12-10 (Firefox in test-all); what 162 does, 2026-12-14.
- **Waiting on:** Firefox under GTK setting the Back and Forward buttons' bits (8 and 16, which Pointer Events requires) in pointer events' `buttons`, Mozilla [bug 2106870](https://bugzilla.mozilla.org/show_bug.cgi?id=2106870), with a fix in review ([D353658](https://phabricator.services.mozilla.com/D353658), [D353659](https://phabricator.services.mozilla.com/D353659)). `KeymapWrapper::InitInputEvent` (widget/gtk/nsGtkKeyUtils.cpp) builds the mask from GDK's first three button masks only. On Linux under X, `xdotool click 8` gives `pointerdown` and `pointerup` with `button` 3 and `buttons` 0; Firefox on Windows, Safari, Chrome and Firefox's own WebDriver BiDi input all set the bits. The web host takes a press and release from the pointerdown and pointerup themselves (`PointerEvent` in `src/host-web/rust/lib.rs`), so a lone press works. Two cases still don't, and lib.rs tests describe Firefox's input for each:
  - **A press made while another button is held is lost** (`a_back_press_under_a_held_button_is_lost_in_firefox_on_linux`). It arrives on a `pointermove` with `button` 3 and `buttons` 1, the same event as its release. Reading the direction from what the tracker holds would recover it, but then a button already down when the mouse came in would read as a press, against "Hosts behave alike".
  - **A held Back or Forward is released early** (`a_held_back_button_ends_at_firefoxs_capture_loss_on_linux`). Firefox counts no button down while one is held, so a main-button click under it ends the pointer capture, and the host's cancel releases the held one.
- **Check:** bug 2106870 is fixed in a Firefox release, and `_FIREFOX_VERSION` (`tools/lib/toolchains.py`) pins that release or a later one.
- **Then:** nothing in the host to undo: both cases start working on their own. The two lib.rs tests then describe input Firefox no longer sends: delete them.

### Firefox on Windows: installed from the candidates zip

- **Since:** 2026-12-10 (Firefox in test-all).
- **Waiting on:** Mozilla publishing a Windows Firefox the provisioner can unpack, with a checksum it lists. Releases ship only installers (a 7z self-extractor and an MSI); the release candidate that became the release has a plain zip of the same build, but neither SHA256SUMS nor the signed SHA512SUMS lists it, so `tools/lib/toolchains.py` pins its checksum itself.
- **Check:** look for a `.zip` under `https://archive.mozilla.org/pub/firefox/releases/<version>/win64/en-US/` and its `win64-aarch64` twin, or the candidates zips in that release's `SHA256SUMS`.
- **Then:** point the Windows assets at the listed files and drop `_FIREFOX_WINDOWS_ZIPS_SHA256`, so `_firefox_sha256` checks every platform against Mozilla's listing.

## Graphics drivers and tools

### AMD's Vulkan driver: parallel demesnes crash it

- **Since:** 2026-12-19 (the rll suite's parallel tests on the AMD Windows box).
- **Waiting on:** an AMD Windows driver whose Vulkan driver (amdvlk64.dll) survives instances and devices being created and destroyed on several threads at once. Seen on a Radeon RX 570 (Polaris) with Adrenalin 25.8.1 and 26.12.1 (drivers 31.0.21923.11000 and 31.0.21927.6001): a fastfail (0xc0000409) in amdvlk64.dll in about one in 25 loaded runs of the rll lib tests. Polaris is on AMD's legacy driver branch, so a fix there is unlikely; newer AMD cards are untested.
- **What we do meanwhile:** every native process keeps one extra instance alive from its first render init to its exit (`INSTANCE_ANCHOR` in `src/rll/rust/render.rs`), so the driver's process-wide state is never torn down and rebuilt under a racing thread.
- **Check:** on an AMD Windows machine with a newer driver, delete `INSTANCE_ANCHOR` and its `call_once` in `render_init_start`, build the rll lib tests (`cargo test -p buckminster-rll --lib --no-run` from `src/`), and run that test binary at its default thread count 300 times, with `./tool.bat test` running back to back in the same checkout as load. Before the anchor this crashed about one run in 25. A bare churn of threads bringing demesnes to Ready and destroying them didn't reproduce it, so use the suite.
- **Then:** the anchor stays while Polaris cards are supported, since their legacy branch is unlikely to be fixed; once they aren't, run the check on a current RDNA card and driver. If 300 runs pass without the anchor, drop `INSTANCE_ANCHOR`, its `call_once` and its comment from `src/rll/rust/render.rs`, the GL comment's sentence pointing at it, and the anchor's mentions from ARCHITECTURE (`src/rll`).

### DXC: no ARM64 Linux prebuilt

- **Since:** 2026-12-27 (ARM64 Linux).
- **Waiting on:** someone publishing DXC for ARM64 Linux that a machine as old as Ubuntu 24.04 can run. Microsoft's releases have x64 Linux only, conda-forge's `directx-shader-compiler` linux-64, osx-64 and win-64, and Ubuntu's own arm64 package needs a newer glibc than 24.04's.
- **Check:** the assets of the latest [DXC release](https://github.com/microsoft/DirectXShaderCompiler/releases), and whether [conda-forge's package](https://anaconda.org/conda-forge/directx-shader-compiler/files) has linux-aarch64 files.
- **What we do meanwhile:** the tool builds the pinned tag from source once per machine, about twelve minutes on GitHub's runner, and CI caches it.
- **Then:** point `("linux", Arch.ARM64)` in `tools/lib/dxc.py` at the download, drop the ARM64 Linux entries of its CMake and Ninja, and the three DXC cache steps of ci.yml's linux-arm64 job.

### lavapipe: processes starting together segfault

- **Since:** 2026-12-26 (ilmarinen's cs-native).
- **Waiting on:** a mesa release whose `get_or_create_user_temp_dir` (`src/util/anon_file.c`) accepts `mkdir` failing with `EEXIST`, or a conda-forge `mesa-lavapipe` built with `memfd_create`, which never calls it. Without either, and without `XDG_RUNTIME_DIR`, mesa makes `/tmp/xdg-runtime-mesa-<uid>` for the file behind device memory, checking for it and then creating it, so of several processes that find it missing at once, all but the first fail. They show it as a segfault inside `vkEnumeratePhysicalDevices`, since lavapipe then destroys a half-made screen, reading a list it hasn't initialized yet (`llvmpipe_create_screen` in `src/gallium/drivers/llvmpipe/lp_screen.c`); a fix for that alone would only turn the segfault into a missing adapter. Both are in mesa 26.2.6 and 26.3.2, and on main as of 2026-12-26. Not reported upstream yet.
- **What we do meanwhile:** resolving the software driver makes the directory before anything runs on it.
- **Check:** `get_or_create_user_temp_dir` on mesa's main and in its latest release, and whether `nm -D` on the `libvulkan_lvp.so` of conda-forge's newest `mesa-lavapipe` lists `memfd_create`.
- **Then:**
  1. Bump `MESA` in `tools/lib/softvulkan.py` to a version with the fix, as the comment there says, once the entry below allows one past 26.2.
  2. Delete `mesa_temp_dir` and `ensure_mesa_temp_dir` from there, their tests, the bump comment's sentence about them, and the call in `tools/lib/toolchains.py`.

### lavapipe 26.3: Firefox's WebGPU fails once half the machine's memory is in use

- **Since:** 2026-12-27.
- **Waiting on:** a conda-forge `mesa-lavapipe` built with `mallinfo2` (glibc 2.33 or later; its builds target 2.17), or a mesa release that fixes what `lvp_GetPhysicalDeviceMemoryProperties2` (`src/gallium/frontends/lavapipe/lvp_device.c`) reports without it. Since 26.3.0 ([mesa!44486](https://gitlab.freedesktop.org/mesa/mesa/-/merge_requests/44486)) lavapipe gives the machine's available memory as the heap's budget, meant to be compared with the process's own use; built without `mallinfo2` it still gives everything in use on the machine as the usage. Firefox has wgpu refuse an allocation that would take usage past 95% of the budget, so with less than about 51% of memory available every WebGPU device fails with "Not enough memory left", on 26.3.2 at 50% available and not at 53%. Before 26.3 the budget was all of the machine's memory, so the pinned 26.2.6 fails the same way only with less than about 5% available. The same code is on main as of 2026-12-27; not reported upstream.
- **What we do meanwhile:** pin mesa 26.2.6, the last conda-forge build before the change.
- **Check:** whether `nm -D` on the `libvulkan_lvp.so` of conda-forge's newest `mesa-lavapipe` lists `mallinfo2`, or the function's branch without it no longer takes the usage from the machine's total memory.
- **Then:** bump `MESA` in `tools/lib/softvulkan.py` as the comment there says, and drop its "Not 26.3 or later" paragraph.

### LunarG: no ARM64 Vulkan SDK for Linux

- **Since:** 2026-12-27 (ARM64 Linux).
- **Waiting on:** LunarG publishing its Vulkan SDK for ARM64 Linux, where the validation layer comes from on x64 Linux.
- **Check:** whether https://vulkan.lunarg.com/sdk/latest.json lists an ARM64 Linux platform, beside linux (x64), mac, windows and warm (ARM64 Windows).
- **What we do meanwhile:** the layer comes from conda-forge, at the same version (`tools/lib/locks/vulkan-layer-linux-aarch64.txt`), whose build needs GCC 14's C++ runtime: Ubuntu 24.04 has it and 22.04 doesn't, so there `--gpu-validation off` is needed.
- **Then:** take the layer from the SDK as x64 Linux does, unless x64 Linux has moved to conda-forge by then, and drop the lock and `_finish_conda_layer`.

## micromamba

### micromamba 2.10: intermittent crash installing offline

- **Since:** 2026-12-21.
- **Waiting on:** a micromamba release with the fix for [mamba-org/mamba#4490](https://github.com/mamba-org/mamba/issues/4490), our PR [mamba-org/mamba#4491](https://github.com/mamba-org/mamba/pull/4491). Since 2.10.0 ([mamba-org/mamba#4328](https://github.com/mamba-org/mamba/pull/4328)), the threads that extract packages call `MultiPackageCache::clear_query_cache` concurrently, erasing from the same maps without a lock, so installing packages that are cached but not yet extracted crashes or hangs at random. That's how the pinned lavapipe installs: 2.10.0 crashed in 2 of 36 installs of its lock, with no message. 2.9.0 predates the race.
- **Check:** whether #4491 (or another fix for #4490) is merged and a release on conda-forge contains it: with a mamba clone, `git tag --contains <merge commit>`. Then run the script in #4490 with that release: every one of its 20 runs should exit 0, where 2.10.0 crashes in most.
- **Then:** bump `_MICROMAMBA_VERSION` and its checksums in `tools/lib/softvulkan.py`, and drop the "Not 2.10.0" sentence above them.

## Rust

### Rust's wasm std emits legacy exceptions

- **Since:** the move to .NET 11.
- **Waiting on:** Rust's prebuilt std for `wasm32-unknown-emscripten` emitting exnref (new-style) wasm exceptions, the kind .NET 11 links with.
- **Check:** on each rustc bump (docs/wasm-toolchain.md checklist, step 4), build without the flag below and see whether the browser still refuses the module.
- **Then:**
  1. Remove `-sBINARYEN_EXTRA_PASSES=--translate-to-exnref` from `src/WasmLink.props`.
  2. Remove fix 4 from docs/wasm-toolchain.md.

### The threaded web build rebuilds Rust's std on stable

- **Since:** 2026-12-05 (the web build variants).
- **Waiting on:** either a prebuilt `wasm32-unknown-emscripten` std built with atomics, or `-Zbuild-std` becoming stable. Until then, every threaded wasm cargo build (`threads_cargo` in `tools/lib/buildtargets.py`: the staticlib's `build-rust-wasm-threads-release` and test-all's `rust-wasm-node-threads` cell; and `export_cargo` there for the threaded web export's own native build) runs the stable toolchain with `RUSTC_BOOTSTRAP=1`, which unlocks unstable flags and gives no stability promise.
- **Check:** on each rustc bump, whether `./tool.bat build build-rust-wasm-threads-release` and a threaded export (`./tool.bat export src/test-projects/usergame web-release-aot-threads <out> --allow-unsafe-threads`) still build, and whether cargo has stabilized `build-std` (the Cargo changelog) or rustup ships an atomics std for the target.
- **Then:**
  1. Drop `RUSTC_BOOTSTRAP` from `threads_cargo` and from `export_cargo`'s threaded branch.
  2. If a prebuilt atomics std exists, drop `-Zbuild-std` (`_THREADS_BUILD_STD`, which both use) and `rust-src` (`src/rust-toolchain.toml`), and the `/rust` path remap that only a rebuilt std needs (`cargodirs.remap_flags`).
  3. Update the threaded row of docs/wasm-toolchain.md's "Web build variants".

## Safari and WebKit

### Safari 26.2: shared memory growth other threads never see

- **Since:** 2026-12-29.
- **Waiting on:** players leaving Safari 26.2 behind, which has WebKit [bug 303387](https://bugs.webkit.org/show_bug.cgi?id=303387); 26.4 has the fix (docs/wasm-toolchain.md "Safari 26.2 and threads").
- **What we do meanwhile:** a threaded page checks for the bug before the runtime starts, and refuses to start on finding it.
- **Check:** iOS 26.2 and 26.3 together are below 0.2% of iOS use worldwide on [StatCounter](https://gs.statcounter.com/ios-version-market-share/mobile-tablet/worldwide), whose CSV download lists every version (2.4% in December 2026).
- **Then:** remove what `git grep -n "303387\|refuseUnseenGrowth\|shared-memory-bug\|growth-"` finds: the check in `src/host-web/cs/wwwroot/Buckminster.Host.Web.lib.module.js`, whose `onRuntimeConfigLoaded` then needs no `async`; the diagnosis in `page-start.js`, and its comment's sentence on a check that is a condition of starting; the `growth-` breakages in `tools/lib/websmoke.py`, with `Breakage.logged`, which only they use; and what the docs say of it (docs/wasm-toolchain.md, ARCHITECTURE.md "Start failure").

### Safari: a thread made while shared memory grows

- **Since:** 2026-12-30.
- **Waiting on:** WebKit [bug 330591](https://bugs.webkit.org/show_bug.cgi?id=330591) (fixed on main 2026-11-19, 327337@main) in every Safari the threaded web builds support. When one thread grows a shared WebAssembly memory just as another gets its instance of the module, that instance can keep the old size: it runs, until it copies or fills memory past that size, which then traps. Safari 27.3.1 has it, by [another project's measurements](https://github.com/Automattic/kandelo/pull/2184).
- **What we do meanwhile:** nothing. The demo's memory grew while a worker's instance was being made in 30 of 3,200 cases (200 loads in Safari 27.2 on GitHub's runner), all as the page starts, when the 16 workers load beside the runtime; every load ran on. That is how often the bug has a chance, not how often it struck, which wasn't measured. A game that crashes in Safari with "Out of bounds memory access" soon after its start would be a reason to work around it, as that project does: read `memory.grow(0)` before and after making an instance, and make it again if the two differ.
- **Check:** the notes of a new Safari, or that project's standalone reproduction in it, linked from its pull request.
- **Then:** remove this entry, and the workaround if there is one by then.

### Safari: lost wakeups in workers

- **Since:** 2026-12-14.
- **Waiting on:** WebKit [bug 325822](https://bugs.webkit.org/show_bug.cgi?id=325822) (fix proposed in [WebKit#77821](https://github.com/WebKit/WebKit/pull/77821)) shipping in every Safari the web builds support. When `Atomics.notify` wakes an `Atomics.waitAsync` in a dedicated worker, WebKit's worker run loop can miss the timer that settles it and sleep until something unrelated arrives; emscripten wakes each thread's proxying mailbox that way, so a threaded build hung with a proxied call unrun (2 of 26 runs of `cs-wasm-browser-safari-release-aot-threads` under Safari 27.2 on the runner, a spindump showing two workers parked in `memory.atomic.wait32`). So every worker of a threaded build keeps a no-op 50 ms timer pending (`install` in `src/host-web/js/library_buckminster_host_web.js`), which gives the run loop a deadline.
- **Check:** the bug is fixed in the oldest Safari the web builds support; then, with the timer removed, `cs-wasm-browser-safari-release-aot-threads` passes 60 runs in a row on the runner (a loop over `./tool.bat test-all --row cs-wasm-browser-safari-release-aot-threads`).
- **Then:** remove the timer and its comment from `install`.

### Safari: WebGPU off in virtual machines

- **Since:** 2026-12-13 (Safari in test-all).
- **Waiting on:** a Safari on GitHub's macOS runner image that carries WebKit's [5335173](https://github.com/WebKit/WebKit/commit/53351731e18b3aa983e69f2c607547da9515decd) ("Default WebGPU to enabled on VMs", bug 319261). Until then WebKit gives no WebGPU adapter in a virtual machine (`kern.hv_vmm_present`) unless the global user default `WebKitAllowWebGPUOnVMs` is set, which `toolchains.Need.SAFARI` provisions on a VM. Safari 27.2 on the macos-26 image (20261207) still needs it.
- **Check:** on the runner, without the default (`defaults delete -g WebKitAllowWebGPUOnVMs`), a page's `navigator.gpu.requestAdapter()` in Safari returns an adapter.
- **Then:** drop the `WebKitAllowWebGPUOnVMs` prerequisite from `_SAFARI_PREREQUISITES` in `tools/lib/toolchains.py`, and `_in_virtual_machine` with it.

### iOS Simulator: no WebGPU in Safari

- **Since:** 2026-12-27.
- **Waiting on:** an iOS Simulator runtime whose WebKit includes [8cc869944c](https://github.com/WebKit/WebKit/commit/8cc869944c) ("Enable WebGPU on ARM64 iOS-family simulators", on WebKit's main since 2026-12-12). Without it, WebKit offers no adapter, since the simulator reports a GPU too old for WebGPU, so a web game starts there but can't draw. As of 2026-12-27 iOS 26.2, 26.4, 26.5 and 27.2 lack it. So no `test-all` row loads a web game in iOS's Safari.
- **Check:** boot the newest iOS runtime on GitHub's macOS image, open a page with `xcrun simctl openurl` that calls `navigator.gpu.requestAdapter()` and posts the answer to a local server, and see whether it is an adapter. Set `WebKitAllowWebGPUOnVMs` in the simulator first (`xcrun simctl spawn <udid> defaults write -g WebKitAllowWebGPUOnVMs -bool YES`), as "Safari: WebGPU off in virtual machines" does on the Mac.
- **Then:** add a row that loads the demo's page there, driven the same way: safaridriver almost never got a session in the simulator (1 of 10 tries on 2026-12-27).

### Safari: no WebDriver BiDi

- **Since:** 2026-12-13 (Safari in test-all).
- **Waiting on:** safaridriver speaking WebDriver BiDi. Asked for a session with `webSocketUrl: true`, safaridriver 27.2 answers `true` rather than a URL (its `safari:experimentalWebSocketUrl` is false), so the Safari driver speaks WebDriver classic, which has no log endpoint and no preload script: the page server injects a console hook into each page instead (`wasmbrowsersafari.CONSOLE_HOOK`), which can't see what the browser itself reports (failed loads, CSP refusals, WebGPU errors not routed through the console).
- **Check:** a new session asked for `webSocketUrl: true` returns a `ws://` URL in its capabilities.
- **Then:** move `tools/lib/wasmbrowsersafari.py` onto BiDi as `wasmbrowserfirefox.py` is (`log.entryAdded` for the console, `script.addPreloadScript`), drop `serve`'s `head_script` if nothing else injects, and see what of the page smoke BiDi lets Safari's run (`websmoke._run_webdriver` names what it leaves out).

### safaridriver: Actions quirks

- **Since:** 2026-12-13 (the Safari page smoke).
- **Waiting on:** safaridriver (27.2) fixing how it performs WebDriver Actions, which the Safari page smoke works around (`websmoke._run_webdriver`, `smokeinput.WebDriverInput`):
  - A key held from an earlier Actions call is forgotten once a later call presses another key, and its release never comes, so each run of steps from a press to its last release goes as one call (`smokeinput.WebDriverGroup`).
  - A second key of a modifier held at once (both Shifts, both Commands) hangs the call, so `windowsmoke.BOTH_SHIFTS_STEPS` is left out.
  - Each scroll is scrolled back as the next begins, so only the first wheel notch is driven.
  - Tab from the page's last focusable element keeps focus in the page, so Tab out of the window is left out. Whether this is the driver's or Safari's default Tab (form controls and links only) is unknown.
- **Check:** in a session, `{keyDown Shift}`, then `{keyDown a, keyUp a}`, then `{keyUp Shift}` as three calls deliver Shift's keyup; one call holding both Shifts returns; two calls each scrolling 40 pixels down give two wheel events of the same sign; Tab from the demo's last semantics field blurs the page.
- **Then:** send each step as its own call and drop `WebDriverGroup`, drive `BOTH_SHIFTS_STEPS`, every wheel notch, and the Tab step, as each check passes.

## wgpu and naga

### wgpu D3D12: integer clears go through f32

- **Since:** 2026-12-10 (Windows CI).
- **Waiting on:** a wgpu-native release containing a wgpu fix that makes D3D12 render-pass clears of 32-bit integer targets exact. wgpu's D3D12 backend clears through `ClearRenderTargetView`, whose clear is FLOAT[4], so a value past 2^24 lands on a neighbour. Reported in [gfx-rs/wgpu#10879](https://github.com/gfx-rs/wgpu/issues/10879), where we offered a regression test (branch `dx12-large-integer-clear` on the `zorbathut/wgpu` fork); a fix PR waits on the maintainers' answer.
- **How it's armed:** render init's clear probe (`ClearProbe` in `src/rll/rust/workaround.rs`) clears a 1×1 R32Uint to 2^24+1 and reads it back, and arms the workaround when the value comes back as an f32 neighbour. So it also arms in a browser whose WebGPU runs on wgpu's D3D12, such as Firefox on Windows (unverified), and it switches itself off once the provider is fixed; every init logs the probe's reading at Info.
- **Check:** `integer_clears_are_still_inexact_where_the_probe_armed_the_workaround` in `src/rll/rust/resource.rs` fails on a D3D12 adapter once a wgpu-native bump (`src/webgpu-sys/wgpu-native-version`) fixes it. It runs in Windows CI on WARP, and locally when the instance is created with `WGPUInstanceExtras` limited to DX12. For Firefox, whose WebGPU is wgpu: the probe's Info line in `cs-wasm-browser-firefox`'s page console on Windows says whether it still arms, and once a Firefox bump carries the fix it reads exact there.
- **Then:**
  1. Delete `src/rll/rust/workaround.rs`'s `ClearDraw`, `clear_draw_needed` and `ClearProbe`, and the `Workarounds` field, file and `RenderState` home if it was the last workaround.
  2. Drop init's Probing stage from `src/rll/rust/render.rs` (`Stage::Probing`, `settle_probe`, `RenderCore`'s probe fields), so the device request goes straight to Ready.
  3. Drop the drawn clear from `RenderPassEncoderEntry::begin` in `src/rll/rust/command.rs`, along with `integer_clear_bits`.
  4. Drop `set_clear_draw` and `backend_is_d3d12` from `src/rll/rust/render.rs`, the probe's tests there, the canary test, the clear-draw tests and `integer_clears_are_exact`'s drawn half in `src/rll/rust/resource.rs`.
  5. Drop the sentence about it in ARCHITECTURE (`src/rll`).

### wgpu Metal: the layer's color space is left unset

- **Since:** 2026-12-28.
- **Waiting on:** a wgpu-native release on wgpu 30 or later, whose Metal backend sets the `CAMetalLayer`'s `colorspace` from the surface configuration as it configures it (by default extended linear sRGB for `Rgba16Float` and sRGB for the rest). wgpu-hal 29 never sets it, so the RLL does, the same way (`layer_color_space_set` in `src/rll/rust/surface.rs`).
- **Check:** `setColorspace` in `metal/surface.rs` of the pinned wgpu-native's wgpu-hal (`src/webgpu-sys/wgpu-native-version`, its `Cargo.lock`'s wgpu-hal), and what color space webgpu.h's surface configuration asks for when it names none.
- **Then:** drop `layer_color_space_set`, `SurfaceEntry`'s `metal_layer` it reads, its test and its two dependencies (`src/rll/Cargo.toml`), and the clause about it from ARCHITECTURE.md's "Color" convention.

### wgpu Vulkan: validation-layer messages silenced

- **Since:** 2026-12-19.
- **Waiting on:** wgpu-hal no longer dropping `VUID-StandaloneSpirv-None-10684` in its Vulkan debug callback (`vulkan/instance.rs`, `debug_utils_messenger_callback`): it silences it as noise from a naga bug, [gfx-rs/wgpu#7696](https://github.com/gfx-rs/wgpu/issues/7696), so GPU validation (ARCHITECTURE.md "GPU validation") can't report invalid SPIR-V of that kind; the shader build warns about it instead ("naga: explicit layout on local and groupshared variables' types" below). The callback also drops a swapchain-resize race (`VUID-VkSwapchainCreateInfoKHR-pNext-07781`), an OBS-layer bug, a bug of layers 1.3.240 to 1.3.250 only (`VUID-vkCmdEndDebugUtilsLabelEXT-commandBuffer-01912`), and a suspected layer bug in `vkCmdCopyImageToBuffer` (`VUID-vkCmdCopyImageToBuffer-pRegions-00184`, KhronosGroup/Vulkan-ValidationLayers#9276). We can't add a messenger of our own: the prebuilt wgpu-native doesn't expose its `VkInstance`.
- **Check:** whether gfx-rs/wgpu#7696 is closed and the filter is gone from the wgpu-hal of the pinned wgpu-native (`src/webgpu-sys/wgpu-native-version`, its `Cargo.lock`'s wgpu-hal).
- **Then:** bump wgpu-native, and drop the 10684 clause from ARCHITECTURE.md "GPU validation"'s accepted limitations (and this entry, if the other four are gone too or judged real false positives).

### naga: explicit layout on local and groupshared variables' types

- **Since:** 2026-12-19 (the Khronos validation layer on the AMD Windows box).
- **Waiting on:** a wgpu-native release whose naga (`src/webgpu-sys/wgpu-native-naga-version`) stops putting `Offset`, `ArrayStride` and `MatrixStride` on the types of Function, Private and Workgroup variables, which Vulkan forbids from SPIR-V 1.5 on (VUID-StandaloneSpirv-None-10684): [gfx-rs/wgpu#7696](https://github.com/gfx-rs/wgpu/issues/7696), with fixes open as #11034 (every case but a type a buffer shares with a local) and #11173 (all of them), and #9295 (Workgroup alone) closed as stale. naga 29.0.3 decorates every struct and array type, so on desktop Vulkan (any Vulkan 1.2+ GPU) the provider turns a WGSL local or `var<private>` struct or array, an array it indexes at run time, and a `var<workgroup>` array or struct into SPIR-V the spec forbids. Drivers accept it so far, and wgpu-hal silences the validation layer's report (`vulkan/instance.rs`). The web is unaffected: browsers compile WGSL themselves.
- **What we do meanwhile:** nothing at run time. The shader build warns, without failing, for each entry point whose Function or Private variables would carry layout (`vulkan_layout_warnings` in `src/shader-compile/rust/main.rs`, printed by shadergen), which in HLSL is a `static const` array, a local array indexed at run time, or a local struct DXC keeps. `groupshared` passes silently, since HLSL has no other way to write it. Known shaders it affects: the RLL's `ClearDraw` vertex shader (`var out`), which runs on Vulkan only when the rll tests force it on, and wgpu-core's timestamp normalization, which runs only with `AUTOMATIC_TIMESTAMP_NORMALIZATION`, a flag we don't set.
- **Check:** whether #7696 has closed with a fix released in naga, and a wgpu-native release carries that naga; then bump wgpu-native in lockstep (`./tool.bat check` enforces the naga pair), reread wgpu-hal's Vulkan writer options (`vulkan/adapter.rs` `naga_options`, `vulkan/device.rs` `compile_stage`) against the copy in `vulkan_layout_warnings`, and run `cargo test -p buckminster-shader-compile`. `a_local_struct_warns_naming_its_entry_point_and_variable` fails once types only locals use lose their layout (#11034 or #11173); `a_local_copy_of_a_buffers_struct_warns` fails only once a type a buffer shares with a local gets an undecorated copy too (#11173); `a_workgroup_array_passes` fails once groupshared is fixed. A fix like #11173 also stops wgpu-hal silencing the VUID, so the validation layer reports any case left.
- **Then:**
  1. Once all three cases are fixed, drop `vulkan_layout_warnings`, `layout_bearing_variables` and their constants and tests from `src/shader-compile/rust/main.rs`, its `warnings` field and the `spv-out` feature (`src/shader-compile/Cargo.toml`), and the `warnings` key from `tests/reflect.json`.
  2. Drop `Compiled.warnings` from `tools/lib/shaderreflect.py` and the printing in `shadergen.build_tree`, with its test.
  3. Drop the warning's sentence from ARCHITECTURE "Shaders", and the CHANGELOG entry if still unreleased.
  4. If only some cases are fixed, narrow the warning to the rest and its tests with it.

### naga mis-sizes non-square row-major matrices

- **Since:** 2026-12-03 (M9).
- **Waiting on:** a naga release that lays out non-square matrices from DXC's SPIR-V correctly. No upstream issue is known yet. The owner's call (M9) still stands: vendor and patch naga ourselves once a shader needs a non-square matrix, and offer the fix upstream.
- **Check:** naga's releases and changelog for row-major or non-square matrix fixes. naga's version moves with wgpu-native's pin (`src/webgpu-sys/wgpu-native-naga-version`).
- **Then:** lift the refusal in `src/shader-compile/rust/main.rs` (the "non-square matrix" check and its test).

### wgpu-native: the iOS Simulator library is named by its builder's path

- **Since:** 2026-12-27.
- **Waiting on:** a wgpu-native release whose iOS archives' `libwgpu_native.dylib` has the install name `@rpath/libwgpu_native.dylib`, as its macOS archives' does (v29.0.1.1's names a path under `/Users/runner/`, where everything linked against it then looks for it).
- **Check:** `otool -D lib/libwgpu_native.dylib` on a new release's `wgpu-ios-aarch64-simulator-release.zip`.
- **Then:** drop `_relocatable_wgpu_native` from `tools/lib/toolchains.py`, and `Asset.finish` from `tools/lib/provision.py` if nothing else uses it.

## winit

### winit: no applicationShouldTerminate hook

- **Since:** 2026-12-14 (macOS desktop).
- **Waiting on:** winit giving an application a say over macOS's Quit (Cmd+Q, the app menu, the Dock, a quit Apple Event), which today ends the process without the engine's teardown. winit 0.30's application delegate doesn't implement `applicationShouldTerminate:`: the handler gets `exiting()` and no `CloseRequested`, and the event loop never returns. An open PR against winit's 0.30 branch adds it as an opt-in feature that turns Quit into `CloseRequested` on every window, as `quit.rs` does: [winit#4692](https://github.com/rust-windowing/winit/pull/4692), unreviewed; we confirmed the bug there with a standalone repro (2026-12-16). winit master doesn't implement `applicationShouldTerminate:` either.
- **Check:** whether winit#4692 merged and a 0.30.x release ships it (then enable its feature), and otherwise winit's changelog for `applicationShouldTerminate` and macOS quit: whether a winit release delivers a quit request to the `ApplicationHandler`, or implements `applicationShouldTerminate:` itself. If it does, `quit::install` logs an error at startup on macOS, since `class_addMethod` then refuses.
- **Then:** route winit's request to the same close requests and delete `src/host-desktop/rust/quit.rs`, its `objc2` dependency, and the `crate::quit` calls in `platform.rs`.

### winit: Wayland key repeat races its timer

- **Since:** 2026-12-18.
- **Waiting on:** a winit release that includes [rust-windowing/winit#4928](https://github.com/rust-windowing/winit/pull/4928), the fix on master for [#4927](https://github.com/rust-windowing/winit/issues/4927): removing a key's repeat timer on release, focus change or a new press races the timer's own event when it fired in the same dispatch, and calloop logs "Received an event for non-existence source". That release is expected to be 0.31: our 0.30 backport, [#4929](https://github.com/rust-windowing/winit/pull/4929), was closed unmerged without comment on 2026-12-22, together with [#4930](https://github.com/rust-windowing/winit/pull/4930), our fix for the `v0.30.x` branch's CI.
- **Check:** whether #4928 has merged, and whether a stable winit release on crates.io contains its merge commit (its changelog lists it, or the release tag has the commit). On 2026-12-23 #4928 and #4927 were open with no maintainer review, and crates.io listed 0.30.13 and 0.31.0 betas up to beta.5.
- **Then:** move to that release. It is a breaking version bump, not just deleting the patch:
  1. Port `src/host-desktop` to the new API and move `src/host-desktop/Cargo.toml`'s exact pin, and its comment, to the release.
  2. Delete the patches the release carries: this one, `0002-wayland-key-repeat-timer-race.patch`, and any other whose fix it includes (see "winit: X11 wheel buttons report every notch twice"). If none remain, delete the series directory, `src/patches/winit+0.30.13/`, and the `winit` entry from `[patch.crates-io]` in `src/Cargo.toml`. Otherwise move the series to the new version: rename the directory, put the new `.crate`'s `cksum` in `sha256`, and rebase the remaining patches onto it.
  3. Run `cargo update -p winit` in `src/`.
  4. Update the notes in ARCHITECTURE (`src/host-desktop`) and PLAN (M12) to match.
- **The patch until then:** the patch file is #4929's single commit, upstream's own `.patch` minus its changelog hunk, applied to the released 0.30.13 crate. #4928 is the same change against master. If GitHub ever loses the PR, the file is the record.

### winit: X11 wheel buttons report every notch twice

- **Since:** 2026-12-05 (M12).
- **Waiting on:** a winit 0.30.x release that includes [rust-windowing/winit#4823](https://github.com/rust-windowing/winit/pull/4823), the 0.30 backport of [#4386](https://github.com/rust-windowing/winit/pull/4386). Master has the fix, so moving to 0.31 also resolves this.
- **Check:** whether #4823 has merged, and whether crates.io lists a winit newer than 0.30.13. On 2026-12-05 the backport's CI was failing on an unrelated `syn` lockfile ambiguity in the `v0.30.x` branch, and no maintainer had commented. We commented to confirm the backport fixes XTEST.
- **Then:** delete `src/patches/winit+0.30.13/0001-x11-wheel-double-notch.patch`. If it was the series' last patch:
  1. Delete the series directory, `src/patches/winit+0.30.13/`, and the `winit` entry from `[patch.crates-io]` in `src/Cargo.toml`.
  2. Move `src/host-desktop/Cargo.toml`'s exact pin to the release.
  3. Run `cargo update -p winit` in `src/`.
  4. Drop the notes in ARCHITECTURE (`src/host-desktop`) and PLAN (M12).

  If other patches remain and the release carries them all, the same steps apply. Otherwise move the series to the new version: rename the directory, put the new `.crate`'s `cksum` in `sha256`, delete the merged patches, and bump the pin.
- **The patch until then:** the patch file is #4823's single commit, upstream's own `.patch`, applied to the released 0.30.13 crate. If GitHub ever loses the PR, the file is the record.
