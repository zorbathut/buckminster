# Changelog
All notable changes to this project will be documented in this file.

## [unreleased]

### Added

- Standalone game projects.
- Initial shader support.
- Improved object binding: value-returning methods, getters, internal methods, consumed parameters, `Option` and `&[Rid]` parameters, and parameter defaults.
  
- `IUsergame`, a project's code entry.
- `HostDesktop`, the desktop bootstrap a project's executable runs.
- `RenderContext.CreateSurface`, a render surface for a window.
- `EngineScope.IterateWithElapsed`, deterministic frame stepping for tests.
- `buckminster_roots!`, binding classes whose identity is the demesne, with creates and exports placed on them.
- `Demesne::state`, typed per-module state on a demesne.
- `#[buckminster_descriptor]`, nested in-only parameter structs that cross the FFI as one arena and bind as classes with defaults.
- `EngineValidationException`, for a call the graphics provider rejected.
- Call scopes (`scope = ...`) on object bindings and placed exports, which may reject a call after it ran.

### Breaking

- The desktop host is a library rather than an executable; the demo game moved to `demo/usergame`.
- `Demesne::render` is replaced by `Demesne::state`.

## [0.0.0-dev] - 2026-12-01

### Added

- First release.
