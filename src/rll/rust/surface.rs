//! The window surface path: create a WGPUSurface from platform handles, configure it to the window size, clear-and-present frames, reconfigure on resize. Surface creation is the RLL's one platform-specific seam, kept isolated here: the platform host passes raw handles as data (`SurfaceSource`) plus an opaque keep-alive that pins the native window for the surface's lifetime, and `surface_create` is a plain Rust API -- platform pointers never cross the FFI. Init deliberately still picks the adapter surface-blind (no compatibleSurface hint); on a hybrid-GPU mismatch the capabilities query comes back unusable and configuration fails soft with a log record -- revisit if it ever bites.
//!
//! Same registry/lock/error discipline as resource.rs: process-global registry, entries carry the owning demesne, the demesne mutex is held by every body, the registry lock is a leaf taken briefly and never while calling anything. Every export checks readiness before resolving the surface handle, so the fail-soft paths stay reachable from headless tests. The frame path (`render_surface_clear`) is a single export for acquire -> clear -> submit -> present, the same collapse as the clear pass: a frame API with acquire/present handles and zero drawable operations would be speculative, and M8 reshapes it when draws exist.

use std::any::Any;
use std::ffi::c_void;
use std::ptr;
use std::sync::{LazyLock, Mutex};

use buckminster_core::demesne::with_demesne;
use buckminster_core::ffi::{FfiCode, FfiError, buckminster_export};
use buckminster_core::handle as core_handle;
use buckminster_core::rid::{Rid, RidAllocator, RidError};
use buckminster_webgpu_sys::webgpu as wg;

use crate::handle;
use crate::render;

const REGISTRY_POISON: &str =
    "RLL surface registry mutex poisoned: a panic escaped while it was held";

// The platform handles a surface is built from, as plain data. The variants mirror webgpu.h's WGPUSurfaceSource* chain structs for the platforms the engine targets; the caller (the platform host) owns mapping its windowing library's handle types onto these.
pub enum SurfaceSource {
    Wayland {
        display: *mut c_void,
        surface: *mut c_void,
    },
    Xlib {
        display: *mut c_void,
        window: u64,
    },
    WindowsHwnd {
        hinstance: *mut c_void,
        hwnd: *mut c_void,
    },
}

// Four states so the frame path can tell a caller bug from the normal parked states: NeverConfigured is misuse (loud every frame -- correct for a bug), ZeroSized parks silently (minimized), Failed parks at debug level (a configure whose capabilities query came back unusable already delivered its error record at the causal call -- repeating it per frame at heartbeat rate would turn a hybrid-GPU mismatch into a crash loop under a throw-on-Error strict sink; a later resize retries the configure and can self-heal).
#[derive(Clone, Copy)]
enum SurfaceConfig {
    NeverConfigured,
    ZeroSized,
    Failed,
    Configured {
        format: wg::WGPUTextureFormat,
        width: u32,
        height: u32,
    },
}

struct SurfaceEntry {
    demesne: Rid<core_handle::Demesne>,
    surface: wg::WGPUSurface,
    config: SurfaceConfig,
    // Pins the native window (an opaque platform object) for the surface's lifetime; held only for its Drop, hence the underscore. Teardown order is load-bearing: wgpuSurfaceRelease must run BEFORE this drops -- releasing the keep-alive first could destroy the native window under a live WGPUSurface, the exact use-after-free the keep-alive exists to prevent. Both release sites (destroy, release_children) release the surface explicitly and then drop the entry.
    _keep_alive: Box<dyn Any + Send>,
}
// Raw wgpu handle; internally synchronized by the provider (same justification as RenderState).
unsafe impl Send for SurfaceEntry {}

static SURFACES: LazyLock<Mutex<RidAllocator<handle::Surface, SurfaceEntry>>> =
    LazyLock::new(|| Mutex::new(RidAllocator::new("rll::surfaces")));

fn invalid_surface_error(rid: Rid<handle::Surface>, why: RidError) -> FfiError {
    FfiError::new(
        FfiCode::InvalidArgument,
        format!("invalid surface handle {:#x}: {why}", rid.raw()),
    )
}

fn lookup_failure(rid: Rid<handle::Surface>) -> RidError {
    if rid.is_null() {
        RidError::Null
    } else {
        RidError::Stale
    }
}

fn foreign_surface_error(raw: u64) -> FfiError {
    FfiError::new(
        FfiCode::InvalidArgument,
        format!("surface handle {raw:#x} belongs to a different demesne"),
    )
}

// Demesne teardown for surfaces, called from RenderState::drop before the device chain releases. Surface released before the entry (and its keep-alive) drops, per the SurfaceEntry comment.
pub(crate) fn release_children(state: &mut render::RenderState) {
    let entries: Vec<SurfaceEntry> = {
        let mut registry = SURFACES.lock().expect(REGISTRY_POISON);
        state
            .surfaces
            .drain(..)
            .map(|rid| {
                registry.remove(rid).unwrap_or_else(|why| {
                    panic!(
                        "demesne children list names surface {:#x} the registry rejects: {why}",
                        rid.raw()
                    )
                })
            })
            .collect()
    };
    for entry in entries {
        unsafe { wg::wgpuSurfaceRelease(entry.surface) };
        drop(entry);
    }
}

/// Creates a WGPUSurface on the demesne's instance from raw platform handles. Not an FFI export: the platform host calls this Rust-to-Rust, keeping platform pointers off the FFI entirely. Fail-soft (null handle + log record) when the demesne has no ready render device -- the host attaches surfaces after pumping to Ready, and a surface on a dead instance could never be configured anyway. The keep-alive is dropped with the surface entry (or immediately on the fail-soft path).
pub fn surface_create(
    demesne: Rid<core_handle::Demesne>,
    source: SurfaceSource,
    keep_alive: Box<dyn Any + Send>,
) -> Result<Rid<handle::Surface>, FfiError> {
    with_demesne(demesne, |d| {
        let Some((_adapter, _device, _queue)) = render::state_mut(d).and_then(|s| s.ready()) else {
            log::error!(
                "surface_create: demesne {:#x} has no ready render device; returning the null handle",
                demesne.raw()
            );
            return Ok(Rid::NULL);
        };
        let instance = render::state_mut(d)
            .expect("readiness was checked above")
            .instance();
        let descriptor_label = wg::WGPUStringView {
            data: ptr::null(),
            length: wg::WGPU_STRLEN as usize,
        };
        // Each arm builds the platform chain struct as a local and creates the surface while it's alive; wgpuInstanceCreateSurface copies what it needs during the call.
        let surface = unsafe {
            match source {
                SurfaceSource::Wayland { display, surface } => {
                    let mut chained = wg::WGPUSurfaceSourceWaylandSurface {
                        chain: wg::WGPUChainedStruct {
                            next: ptr::null_mut(),
                            sType: wg::WGPUSType_WGPUSType_SurfaceSourceWaylandSurface,
                        },
                        display,
                        surface,
                    };
                    let descriptor = wg::WGPUSurfaceDescriptor {
                        nextInChain: &raw mut chained.chain,
                        label: descriptor_label,
                    };
                    wg::wgpuInstanceCreateSurface(instance, &descriptor)
                }
                SurfaceSource::Xlib { display, window } => {
                    let mut chained = wg::WGPUSurfaceSourceXlibWindow {
                        chain: wg::WGPUChainedStruct {
                            next: ptr::null_mut(),
                            sType: wg::WGPUSType_WGPUSType_SurfaceSourceXlibWindow,
                        },
                        display,
                        window,
                    };
                    let descriptor = wg::WGPUSurfaceDescriptor {
                        nextInChain: &raw mut chained.chain,
                        label: descriptor_label,
                    };
                    wg::wgpuInstanceCreateSurface(instance, &descriptor)
                }
                SurfaceSource::WindowsHwnd { hinstance, hwnd } => {
                    let mut chained = wg::WGPUSurfaceSourceWindowsHWND {
                        chain: wg::WGPUChainedStruct {
                            next: ptr::null_mut(),
                            sType: wg::WGPUSType_WGPUSType_SurfaceSourceWindowsHWND,
                        },
                        hinstance,
                        hwnd,
                    };
                    let descriptor = wg::WGPUSurfaceDescriptor {
                        nextInChain: &raw mut chained.chain,
                        label: descriptor_label,
                    };
                    wg::wgpuInstanceCreateSurface(instance, &descriptor)
                }
            }
        };
        if surface.is_null() {
            log::error!(
                "surface_create: wgpuInstanceCreateSurface returned null on demesne {:#x}; returning the null handle",
                demesne.raw()
            );
            return Ok(Rid::NULL);
        }
        let rid = SURFACES
            .lock()
            .expect(REGISTRY_POISON)
            .insert(SurfaceEntry {
                demesne,
                surface,
                config: SurfaceConfig::NeverConfigured,
                _keep_alive: keep_alive,
            });
        render::state_mut(d)
            .expect("readiness was checked above")
            .surfaces
            .push(rid);
        Ok(rid)
    })
}

unsafe fn configure_raw(
    surface: wg::WGPUSurface,
    device: wg::WGPUDevice,
    format: wg::WGPUTextureFormat,
    width: u32,
    height: u32,
) {
    let configuration = wg::WGPUSurfaceConfiguration {
        nextInChain: ptr::null_mut(),
        device,
        format,
        usage: wg::WGPUTextureUsage_RenderAttachment,
        width,
        height,
        viewFormatCount: 0,
        viewFormats: ptr::null(),
        // Auto alpha and Undefined present mode: the spec-guaranteed defaults (Inherit-equivalent compositing, Fifo vsync).
        alphaMode: wg::WGPUCompositeAlphaMode_WGPUCompositeAlphaMode_Auto,
        presentMode: wg::WGPUPresentMode_WGPUPresentMode_Undefined,
    };
    unsafe { wg::wgpuSurfaceConfigure(surface, &configuration) };
}

/// Configures (or reconfigures, on resize) the surface to the given pixel size, using the surface's preferred format. A zero size parks the surface (the minimized state); frames silently skip until a nonzero reconfigure. Fail-soft when the demesne has no ready render device.
#[buckminster_export]
fn render_surface_configure(
    demesne: Rid<core_handle::Demesne>,
    surface: Rid<handle::Surface>,
    width: u32,
    height: u32,
) -> Result<(), FfiError> {
    with_demesne(demesne, |d| {
        let Some((adapter, device, _queue)) = render::state_mut(d).and_then(|s| s.ready()) else {
            log::error!(
                "render_surface_configure: demesne {:#x} has no ready render device; ignoring",
                demesne.raw()
            );
            return Ok(());
        };
        let raw_surface = {
            let registry = SURFACES.lock().expect(REGISTRY_POISON);
            let entry = registry
                .get(surface)
                .ok_or_else(|| invalid_surface_error(surface, lookup_failure(surface)))?;
            if entry.demesne != demesne {
                return Err(foreign_surface_error(surface.raw()));
            }
            entry.surface
        };
        if width == 0 || height == 0 {
            unsafe { wg::wgpuSurfaceUnconfigure(raw_surface) };
            set_config(surface, SurfaceConfig::ZeroSized);
            return Ok(());
        }
        // The surface dictates its format: capabilities.formats is preference-ordered, and forcing a format the surface doesn't list is a validation error. freeMembers takes the struct by value and must run (the capability arrays are provider allocations).
        let format = unsafe {
            let mut capabilities = std::mem::zeroed::<wg::WGPUSurfaceCapabilities>();
            let status = wg::wgpuSurfaceGetCapabilities(raw_surface, adapter, &mut capabilities);
            if status != wg::WGPUStatus_WGPUStatus_Success || capabilities.formatCount == 0 {
                wg::wgpuSurfaceCapabilitiesFreeMembers(capabilities);
                log::error!(
                    "render_surface_configure: surface capabilities unavailable on demesne {:#x} (status {status}, {} formats); the adapter may not be able to present to this surface",
                    demesne.raw(),
                    capabilities.formatCount
                );
                // Park rather than leave NeverConfigured: this record is the loud part, and the frame path must not repeat it per frame (SurfaceConfig's comment).
                set_config(surface, SurfaceConfig::Failed);
                return Ok(());
            }
            let format = *capabilities.formats;
            wg::wgpuSurfaceCapabilitiesFreeMembers(capabilities);
            format
        };
        unsafe { configure_raw(raw_surface, device, format, width, height) };
        set_config(
            surface,
            SurfaceConfig::Configured {
                format,
                width,
                height,
            },
        );
        Ok(())
    })
}

fn set_config(surface: Rid<handle::Surface>, config: SurfaceConfig) {
    let mut registry = SURFACES.lock().expect(REGISTRY_POISON);
    registry
        .get_mut(surface)
        .expect("configure and destroy serialize under the owning demesne's mutex, so the entry cannot vanish mid-call")
        .config = config;
}

/// Renders one frame: acquires the surface's current texture, clears it to the given color, submits, and presents. Skips the frame -- at debug level, this is normal churn -- when the surface is parked (zero-size), occluded, or mid-resize; a surface that was never configured is a caller bug (error record + skip).
#[buckminster_export]
fn render_surface_clear(
    demesne: Rid<core_handle::Demesne>,
    surface: Rid<handle::Surface>,
    r: f64,
    g: f64,
    b: f64,
    a: f64,
) -> Result<(), FfiError> {
    with_demesne(demesne, |d| {
        let Some((_adapter, device, queue)) = render::state_mut(d).and_then(|s| s.ready()) else {
            log::error!(
                "render_surface_clear: demesne {:#x} has no ready render device; skipping the frame",
                demesne.raw()
            );
            return Ok(());
        };
        let (raw_surface, config) = {
            let registry = SURFACES.lock().expect(REGISTRY_POISON);
            let entry = registry
                .get(surface)
                .ok_or_else(|| invalid_surface_error(surface, lookup_failure(surface)))?;
            if entry.demesne != demesne {
                return Err(foreign_surface_error(surface.raw()));
            }
            (entry.surface, entry.config)
        };
        let SurfaceConfig::Configured {
            format,
            width,
            height,
        } = config
        else {
            match config {
                SurfaceConfig::NeverConfigured => {
                    log::error!(
                        "render_surface_clear: surface {:#x} was never configured; skipping the frame",
                        surface.raw()
                    );
                }
                SurfaceConfig::Failed => {
                    log::debug!(
                        "render_surface_clear: surface {:#x} has no usable configuration (the configure-time record has the why); skipping the frame",
                        surface.raw()
                    );
                }
                // Zero-size (minimized) is a normal parked state; stay silent.
                SurfaceConfig::ZeroSized | SurfaceConfig::Configured { .. } => {}
            }
            return Ok(());
        };
        // Acquire, with one self-heal reconfigure on Outdated. The acquired texture is ReturnedWithOwnership on EVERY status, so each exit path releases a non-null texture. A post-retry failure skips at debug level: the stored size may be stale until the resize event arrives, and frames skipping until then is the intended shape.
        let texture = 'acquire: {
            for attempt in 0..2 {
                let mut surface_texture = unsafe { std::mem::zeroed::<wg::WGPUSurfaceTexture>() };
                unsafe { wg::wgpuSurfaceGetCurrentTexture(raw_surface, &mut surface_texture) };
                let status = surface_texture.status;
                let release_texture = || {
                    if !surface_texture.texture.is_null() {
                        unsafe { wg::wgpuTextureRelease(surface_texture.texture) };
                    }
                };
                #[allow(non_upper_case_globals)]
                match status {
                    wg::WGPUSurfaceGetCurrentTextureStatus_WGPUSurfaceGetCurrentTextureStatus_SuccessOptimal
                    | wg::WGPUSurfaceGetCurrentTextureStatus_WGPUSurfaceGetCurrentTextureStatus_SuccessSuboptimal => {
                        break 'acquire surface_texture.texture;
                    }
                    wg::WGPUSurfaceGetCurrentTextureStatus_WGPUSurfaceGetCurrentTextureStatus_Outdated => {
                        release_texture();
                        if attempt == 0 {
                            unsafe { configure_raw(raw_surface, device, format, width, height) };
                            continue;
                        }
                        log::debug!(
                            "render_surface_clear: surface {:#x} still outdated after reconfigure; skipping the frame",
                            surface.raw()
                        );
                        return Ok(());
                    }
                    wg::WGPUSurfaceGetCurrentTextureStatus_WGPUSurfaceGetCurrentTextureStatus_Timeout => {
                        release_texture();
                        log::debug!(
                            "render_surface_clear: surface {:#x} acquire timed out; skipping the frame",
                            surface.raw()
                        );
                        return Ok(());
                    }
                    // vendor: wgpu-native reports occlusion (window minimized/covered) through an extension status value in the standard field; the surface stays valid and the frame just skips.
                    buckminster_webgpu_sys::wgpu_native::WGPUNativeSurfaceGetCurrentTextureStatus_WGPUSurfaceGetCurrentTextureStatus_Occluded => {
                        release_texture();
                        log::debug!(
                            "render_surface_clear: surface {:#x} is occluded; skipping the frame",
                            surface.raw()
                        );
                        return Ok(());
                    }
                    _ => {
                        release_texture();
                        // Lost/Error stay loud per frame deliberately: unlike the parked config states, a persisting acquire failure is live breakage that should not fade into a single scrolled-away record.
                        log::error!(
                            "render_surface_clear: surface {:#x} acquire failed with status {status}; skipping the frame",
                            surface.raw()
                        );
                        return Ok(());
                    }
                }
            }
            unreachable!("the acquire loop returns or breaks on every path within two attempts");
        };
        let attachment_view = unsafe { wg::wgpuTextureCreateView(texture, ptr::null()) };
        let attachment = wg::WGPURenderPassColorAttachment {
            nextInChain: ptr::null_mut(),
            view: attachment_view,
            depthSlice: wg::WGPU_DEPTH_SLICE_UNDEFINED,
            resolveTarget: ptr::null_mut(),
            loadOp: wg::WGPULoadOp_WGPULoadOp_Clear,
            storeOp: wg::WGPUStoreOp_WGPUStoreOp_Store,
            clearValue: wg::WGPUColor { r, g, b, a },
        };
        let descriptor = wg::WGPURenderPassDescriptor {
            nextInChain: ptr::null_mut(),
            label: wg::WGPUStringView {
                data: ptr::null(),
                length: wg::WGPU_STRLEN as usize,
            },
            colorAttachmentCount: 1,
            colorAttachments: &attachment,
            depthStencilAttachment: ptr::null(),
            occlusionQuerySet: ptr::null_mut(),
            timestampWrites: ptr::null(),
        };
        unsafe {
            let encoder = wg::wgpuDeviceCreateCommandEncoder(device, ptr::null());
            let pass = wg::wgpuCommandEncoderBeginRenderPass(encoder, &descriptor);
            wg::wgpuRenderPassEncoderEnd(pass);
            wg::wgpuRenderPassEncoderRelease(pass);
            let commands = wg::wgpuCommandEncoderFinish(encoder, ptr::null());
            wg::wgpuQueueSubmit(queue, 1, &commands);
            wg::wgpuCommandBufferRelease(commands);
            wg::wgpuCommandEncoderRelease(encoder);
            let present_status = wg::wgpuSurfacePresent(raw_surface);
            if present_status != wg::WGPUStatus_WGPUStatus_Success {
                log::error!(
                    "render_surface_clear: present failed with status {present_status} on surface {:#x}",
                    surface.raw()
                );
            }
            wg::wgpuTextureViewRelease(attachment_view);
            wg::wgpuTextureRelease(texture);
        }
        Ok(())
    })
}

/// Destroys a surface, releasing its GPU object (and the platform keep-alive pinning the native window) immediately rather than at demesne teardown.
#[buckminster_export]
fn render_surface_destroy(
    demesne: Rid<core_handle::Demesne>,
    surface: Rid<handle::Surface>,
) -> Result<(), FfiError> {
    with_demesne(demesne, |d| {
        let entry = {
            let mut registry = SURFACES.lock().expect(REGISTRY_POISON);
            if let Some(entry) = registry.get(surface)
                && entry.demesne != demesne
            {
                return Err(foreign_surface_error(surface.raw()));
            }
            match registry.remove(surface) {
                Ok(entry) => entry,
                Err(why) => return Err(invalid_surface_error(surface, why)),
            }
        };
        // Surface release before the entry (and its keep-alive) drops, per the SurfaceEntry comment.
        unsafe { wg::wgpuSurfaceRelease(entry.surface) };
        drop(entry);
        render::state_mut(d)
            .expect("a live surface implies render state")
            .surfaces
            .retain(|&rid| rid != surface);
        Ok(())
    })
}

// Native-only like the rest of the crate; the ready-demesne tests need a WebGPU adapter (CI installs mesa-vulkan-drivers). Real surfaces need a live window, so coverage here is exactly the headless-reachable set: fail-soft ordering, lifecycle errors, and keep-alive accounting.
#[cfg(test)]
#[cfg(not(target_os = "emscripten"))]
mod tests {
    use std::sync::mpsc;

    use buckminster_core::demesne::{demesne_create, demesne_destroy};

    use crate::render::{render_init_start, render_pump};

    use super::*;

    fn ok<T>(result: Result<T, FfiError>, what: &str) -> T {
        match result {
            Ok(value) => value,
            Err(error) => panic!("{what}: {}", error.message),
        }
    }

    fn ready_demesne() -> Rid<core_handle::Demesne> {
        let demesne = ok(demesne_create(), "demesne create failed");
        ok(render_init_start(demesne), "init start failed");
        let mut pumps = 0;
        loop {
            let (ready, failed) = ok(render_pump(demesne), "pump failed");
            assert!(!failed, "render init failed while preparing a test demesne");
            if ready {
                break demesne;
            }
            pumps += 1;
            assert!(pumps < 1000, "render init never became ready");
        }
    }

    struct DropProbe(mpsc::Sender<()>);
    impl Drop for DropProbe {
        fn drop(&mut self) {
            let _ = self.0.send(());
        }
    }

    // The fail-soft path must not hold the keep-alive: no surface entry exists to pin the window, so the probe drops before the call returns.
    #[test]
    fn create_without_ready_device_is_null_and_drops_the_keep_alive() {
        let demesne = ok(demesne_create(), "demesne create failed");
        let (sender, receiver) = mpsc::channel();
        let surface = ok(
            surface_create(
                demesne,
                SurfaceSource::Xlib {
                    display: ptr::null_mut(),
                    window: 0,
                },
                Box::new(DropProbe(sender)),
            ),
            "surface create errored instead of fail-softing",
        );
        assert!(
            surface.is_null(),
            "a demesne with no render device must yield the null handle"
        );
        receiver
            .try_recv()
            .expect("the keep-alive must drop on the fail-soft path");
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Readiness is checked before handle resolution: on a non-ready demesne even a null surface handle takes the fail-soft branch, not the lifecycle branch.
    #[test]
    fn configure_and_clear_before_ready_fail_soft() {
        let demesne = ok(demesne_create(), "demesne create failed");
        ok(
            render_surface_configure(demesne, Rid::NULL, 64, 64),
            "configure before ready must fail-soft, not error",
        );
        ok(
            render_surface_clear(demesne, Rid::NULL, 0.0, 0.0, 0.0, 1.0),
            "clear before ready must fail-soft, not error",
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // A dummy registry entry (null WGPUSurface, unit keep-alive) makes the stale and foreign arms reachable without a live window: every one of those paths errors before touching entry.surface. Cleanup goes through the registry directly -- destroy would wgpuSurfaceRelease the null pointer.
    fn insert_dummy_entry(demesne: Rid<core_handle::Demesne>) -> Rid<handle::Surface> {
        SURFACES
            .lock()
            .expect(REGISTRY_POISON)
            .insert(SurfaceEntry {
                demesne,
                surface: ptr::null_mut(),
                config: SurfaceConfig::NeverConfigured,
                _keep_alive: Box::new(()),
            })
    }

    fn remove_dummy_entry(surface: Rid<handle::Surface>) {
        SURFACES
            .lock()
            .expect(REGISTRY_POISON)
            .remove(surface)
            .expect("the dummy entry was inserted by this test");
    }

    #[test]
    fn stale_handles_on_a_ready_demesne_are_loud() {
        let demesne = ready_demesne();
        let surface = insert_dummy_entry(demesne);
        remove_dummy_entry(surface);
        let error = render_surface_configure(demesne, surface, 4, 4)
            .expect_err("a removed handle must be stale");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error = render_surface_clear(demesne, surface, 0.0, 0.0, 0.0, 1.0)
            .expect_err("a removed handle must be stale");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error =
            render_surface_destroy(demesne, surface).expect_err("a removed handle must be stale");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    #[test]
    fn foreign_handles_are_rejected_before_any_use() {
        let owner = ready_demesne();
        let other = ready_demesne();
        let surface = insert_dummy_entry(owner);
        let error = render_surface_configure(other, surface, 4, 4)
            .expect_err("a foreign handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error = render_surface_clear(other, surface, 0.0, 0.0, 0.0, 1.0)
            .expect_err("a foreign handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        // Destroy peeks before removing, so the foreign entry survives the rejected call.
        let error =
            render_surface_destroy(other, surface).expect_err("a foreign handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        remove_dummy_entry(surface);
        ok(demesne_destroy(owner), "owner demesne destroy failed");
        ok(demesne_destroy(other), "other demesne destroy failed");
    }

    // On a ready demesne the same null handle is a lifecycle bug: the fail-soft cascade's canonical value fed onward fails hard, per the convention.
    #[test]
    fn null_handles_on_a_ready_demesne_are_loud() {
        let demesne = ready_demesne();
        let error = render_surface_configure(demesne, Rid::NULL, 64, 64)
            .expect_err("the null handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error = render_surface_clear(demesne, Rid::NULL, 0.0, 0.0, 0.0, 1.0)
            .expect_err("the null handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error = render_surface_destroy(demesne, Rid::NULL)
            .expect_err("the null handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }
}
