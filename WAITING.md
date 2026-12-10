# Waiting

Workarounds and fixes that wait on something outside this repo: an upstream merge, a release, a toolchain change. Each entry names what it waits on, how to check, and what to undo once it lands. Go over the list monthly and resolve whatever can be resolved.

This is not PLAN.md's "Consciously deferred" list, which holds work we chose to postpone. An entry belongs here only when something someone else does would let us remove code or a pin. Add one whenever a workaround goes in for an upstream bug, and remove it in the commit that removes the workaround.

## wgpu D3D12: integer clears go through f32

- **Since:** 2026-12-10 (Windows CI).
- **Waiting on:** a wgpu-native release containing a wgpu fix that makes D3D12 render-pass clears of 32-bit integer targets exact. wgpu's D3D12 backend clears through `ClearRenderTargetView`, whose clear is FLOAT[4], so a value past 2^24 lands on a neighbour. Reported in [gfx-rs/wgpu#10879](https://github.com/gfx-rs/wgpu/issues/10879), where we offered a regression test (branch `dx12-large-integer-clear` on the `zorbathut/wgpu` fork); a fix PR waits on the maintainers' answer.
- **How it's armed:** render init's clear probe (`ClearProbe` in `src/rll/rust/workaround.rs`) clears a 1×1 R32Uint to 2^24+1 and reads it back, and arms the workaround when the value comes back as an f32 neighbour. So it also arms in a browser whose WebGPU runs on wgpu's D3D12, such as Firefox on Windows (unverified), and it switches itself off once the provider is fixed; every init logs the probe's reading at Info.
- **Check:** `integer_clears_are_still_inexact_where_the_probe_armed_the_workaround` in `src/rll/rust/resource.rs` fails on a D3D12 adapter once a wgpu-native bump (`src/webgpu-sys/wgpu-native-version`) fixes it. It runs in Windows CI on WARP, and locally when the instance is created with `WGPUInstanceExtras` limited to DX12. For Firefox, the probe's Info line in a browser run on Windows says whether it still arms; test-all drives only Chrome so far, so that run is by hand.
- **Then:**
  1. Delete `src/rll/rust/workaround.rs`'s `ClearDraw`, `clear_draw_needed` and `ClearProbe`, and the `Workarounds` field, file and `RenderState` home if it was the last workaround.
  2. Drop init's Probing stage from `src/rll/rust/render.rs` (`Stage::Probing`, `settle_probe`, `RenderCore`'s probe fields), so the device request goes straight to Ready.
  3. Drop the drawn clear from `RenderPassEncoderEntry::begin` in `src/rll/rust/command.rs`, along with `integer_clear_bits`.
  4. Drop `set_clear_draw` and `backend_is_d3d12` from `src/rll/rust/render.rs`, the probe's tests there, the canary test, the clear-draw tests and `integer_clears_are_exact`'s drawn half in `src/rll/rust/resource.rs`.
  5. Drop the sentence about it in ARCHITECTURE (`src/rll`).

## Mono wasm AOT: a generic element-equality loop traps

- **Since:** 2026-12-09 (M18).
- **Waiting on:** a .NET fix for Mono's wasm AOT, which traps with "function signature mismatch" in `LayoutDropdown<int>.SameAsShown` when it compared options in a loop over `EqualityComparer<DropdownOption<T>>.Default.Equals` (release-aot cells, and a hang in release-aot-threads). Not yet reported upstream: it needs a minimal repro first, which nobody has made.
- **Check:** restore the loop (`value[i]` against `options[i]` through `EqualityComparer<DropdownOption<T>>.Default`) and run the `cs-wasm-node-release-aot` cell on a newer .NET 11 SDK.
- **Then:** let `SameAsShown` in `src/ui/cs/LayoutDropdown.cs` compare any `IReadOnlyList` in place, dropping the array and `List` cases and the comment pointing here.

## winit: X11 wheel buttons report every notch twice

- **Since:** 2026-12-05 (M12).
- **Waiting on:** a winit 0.30.x release that includes [rust-windowing/winit#4823](https://github.com/rust-windowing/winit/pull/4823), the 0.30 backport of [#4386](https://github.com/rust-windowing/winit/pull/4386). Master has the fix, so moving to 0.31 also resolves this.
- **Check:** whether #4823 has merged, and whether crates.io lists a winit newer than 0.30.13. On 2026-12-05 the backport's CI was failing on an unrelated `syn` lockfile ambiguity in the `v0.30.x` branch, and no maintainer had commented. We commented to confirm the backport fixes XTEST.
- **Then:**
  1. Delete the `winit` entry from `[patch.crates-io]` in `src/Cargo.toml`, and the section if it is the last entry.
  2. Move `src/host-desktop/Cargo.toml`'s exact pin to the release.
  3. Run `cargo update -p winit`. This also moves `dpi` back to the crates.io release.
  4. Drop the notes in ARCHITECTURE (`src/host-desktop`) and PLAN (M12).
- **The pin until then:** the pinned commit is #4823's single commit on tag `v0.30.13`. If GitHub ever loses it, re-create it by applying #4386's release-event guard to that tag.

## emdawnwebgpu: the canvas selector is read as a C string

- **Since:** 2026-12-04 (M8).
- **Waiting on:** Dawn CL [368435](https://dawn-review.googlesource.com/c/dawn/+/368435), "[emdawnwebgpu] Read the canvas selector with its string view's length", to merge, and then on an emdawnwebgpu release that contains it. The commit is also on the `emdawnwebgpu-canvas-selector-length` branch of the `zorbathut/dawn` fork (`../dawn`).
- **Check:** the CL's status, then the releases after the pinned `_EMDAWNWEBGPU_TAG` in `tools/lib/toolchains.py`.
- **Then:**
  1. Bump the pin, running docs/wasm-toolchain.md's re-verification checklist.
  2. Change `SurfaceSource::Canvas` in `src/rll/rust/surface.rs` back to a plain length-bounded string with no `CString`.
  3. Drop the "emdawnwebgpu reads a canvas selector as a C string" note in docs/wasm-toolchain.md.

## Rust's wasm std emits legacy exceptions

- **Since:** the move to .NET 11.
- **Waiting on:** Rust's prebuilt std for `wasm32-unknown-emscripten` emitting exnref (new-style) wasm exceptions, the kind .NET 11 links with.
- **Check:** on each rustc bump (docs/wasm-toolchain.md checklist, step 4), build without the flag below and see whether the browser still refuses the module.
- **Then:**
  1. Remove `-sBINARYEN_EXTRA_PASSES=--translate-to-exnref` from `src/WasmLink.props`.
  2. Remove fix 4 from docs/wasm-toolchain.md.

## The threaded web build rebuilds Rust's std on stable

- **Since:** 2026-12-05 (the web build variants).
- **Waiting on:** either a prebuilt `wasm32-unknown-emscripten` std built with atomics, or `-Zbuild-std` becoming stable. Until then, every threaded wasm cargo build (`threads_cargo` in `tools/lib/buildtargets.py`: the staticlib's `build-rust-wasm-threads` and test-all's `rust-wasm-node-threads` cell) runs the stable toolchain with `RUSTC_BOOTSTRAP=1`, which unlocks unstable flags and gives no stability promise.
- **Check:** on each rustc bump, whether `./tool.bat build build-rust-wasm-threads` still builds, and whether cargo has stabilized `build-std` (the Cargo changelog) or rustup ships an atomics std for the target.
- **Then:**
  1. Drop `RUSTC_BOOTSTRAP` from `threads_cargo`.
  2. If a prebuilt atomics std exists, drop `-Zbuild-std` and `rust-src` (`src/rust-toolchain.toml`).
  3. Update the threaded row of docs/wasm-toolchain.md's "Web build variants".

## naga mis-sizes non-square row-major matrices

- **Since:** 2026-12-03 (M9).
- **Waiting on:** a naga release that lays out non-square matrices from DXC's SPIR-V correctly. No upstream issue is known yet. The owner's call (M9) still stands: vendor and patch naga ourselves once a shader needs a non-square matrix, and offer the fix upstream.
- **Check:** naga's releases and changelog for row-major or non-square matrix fixes. naga's version moves with wgpu-native's pin (`src/webgpu-sys/wgpu-native-naga-version`).
- **Then:** lift the refusal in `src/shader-compile/rust/main.rs` (the "non-square matrix" check and its test).
