//! The render surfaces of a phone app's one window, whose native window the system takes back and gives again while the game keeps its own: a phone host presents through this, so every one takes them through that alike (ARCHITECTURE "A window without its native window").

use std::cell::RefCell;

use buckminster_core::ffi::FfiError;
use buckminster_core::handle::Demesne;
use buckminster_core::rid::Rid;

use crate::handle::Surface;
use crate::surface::{
    SurfaceSource, render_surface_create, render_surface_window_release,
    render_surface_window_return,
};

/// Kept by the thread that has the window. No borrow is held over the host's `source`, which may call the system and so be called back by it.
pub struct WindowSurfaces {
    // Leads what is logged.
    host: &'static str,
    // One the game destroyed stays until the native window next goes or comes.
    surfaces: RefCell<Vec<(Rid<Demesne>, Rid<Surface>)>>,
}

impl WindowSurfaces {
    pub const fn new(host: &'static str) -> WindowSurfaces {
        WindowSurfaces {
            host,
            surfaces: RefCell::new(Vec::new()),
        }
    }

    /// Creates a render surface presenting to `window`, or, with None while the system has it back, to the next one given. The null handle, with the reason logged, when the demesne has no ready render device.
    pub fn create(
        &self,
        demesne: Rid<Demesne>,
        window: Option<SurfaceSource>,
    ) -> Result<Rid<Surface>, FfiError> {
        let surface =
            render_surface_create(demesne, window.unwrap_or_else(SurfaceSource::windowless))?;
        if !surface.is_null() {
            self.surfaces.borrow_mut().push((demesne, surface));
        }
        Ok(surface)
    }

    pub fn is_empty(&self) -> bool {
        self.surfaces.borrow().is_empty()
    }

    /// The game closed its window, so what it presents to no longer follows the app's.
    pub fn forget(&self) {
        self.surfaces.borrow_mut().clear();
    }

    /// The system takes the native window back: once this returns nothing draws there.
    pub fn window_release(&self) {
        self.each("let go of the app's window", render_surface_window_release);
    }

    /// The app has a native window again, which `source` gives each surface; None, which it reported, leaves that one without.
    pub fn window_return(&self, source: impl Fn() -> Option<SurfaceSource>) {
        self.each("draw in the app's window", |demesne, surface| {
            source().map_or(Ok(true), |source| {
                render_surface_window_return(demesne, surface, source)
            })
        });
    }

    // Tells each, forgetting those the game has destroyed, for which `tell` returns false.
    fn each(
        &self,
        what: &str,
        tell: impl Fn(Rid<Demesne>, Rid<Surface>) -> Result<bool, FfiError>,
    ) {
        let mut surfaces = self.surfaces.take();
        surfaces.retain(|&(demesne, surface)| match tell(demesne, surface) {
            Ok(alive) => alive,
            Err(error) => {
                log::error!(
                    "{}: render surface {:#x} can't {what}: {}",
                    self.host,
                    surface.raw(),
                    error.message
                );
                true
            }
        });
        let made_meanwhile = self.surfaces.replace(surfaces);
        self.surfaces.borrow_mut().extend(made_meanwhile);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    // What the surfaces themselves do with a window is surface.rs's to test.
    #[buckminster_test_support::test]
    fn a_destroyed_surface_is_forgotten_and_one_made_meanwhile_kept() {
        let demesne = Rid::from_raw(1);
        let surface = |raw| (demesne, Rid::<Surface>::from_raw(raw));
        let surfaces = WindowSurfaces::new("test");
        surfaces
            .surfaces
            .borrow_mut()
            .extend([surface(1), surface(2), surface(3)]);
        surfaces.each("be told", |_, told| {
            if told.raw() == 1 {
                surfaces.surfaces.borrow_mut().push(surface(4));
            }
            Ok(told.raw() != 2)
        });
        assert_eq!(
            *surfaces.surfaces.borrow(),
            [surface(1), surface(3), surface(4)]
        );
        surfaces.forget();
        assert!(surfaces.is_empty());
    }
}
