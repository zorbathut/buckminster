# Changelog
All notable changes to this project will be documented in this file.

## [unreleased]

### Added

- Standalone game projects.
- Initial shader support.
  
- `IUsergame`, a project's code entry.
- `HostDesktop`, the desktop bootstrap a project's executable runs.
- `RenderContext.CreateSurface`, a render surface for a window.
- `EngineScope.IterateWithElapsed`, deterministic frame stepping for tests.


### Breaking

- The desktop host is a library rather than an executable; the demo game moved to `demo/usergame`.

## [0.0.0-dev] - 2026-12-01

### Added

- First release.
