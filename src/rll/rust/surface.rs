//! The window surface path: create a WGPUSurface from platform handles, configure it to the window size, clear-and-present frames, reconfigure on resize. Surface creation is the RLL's one platform-specific seam, kept isolated here: the platform host passes raw handles as data (`SurfaceSource`) plus an opaque keep-alive that pins the native window for the surface's lifetime, and `render_surface_create` is a plain Rust API -- platform pointers never cross the FFI. Init deliberately still picks the adapter surface-blind (no compatibleSurface hint); on a hybrid-GPU mismatch the capabilities query comes back unusable and configuration fails soft with a log record -- revisit if it ever bites.
//!
//! Same storage/wrapper discipline as resource.rs: entries live in the demesne's own RenderState registry (nested-in-parent), every body runs under the demesne mutex, the thin wrappers are hand-written in the exact shape #[buckminster_object] will generate, and a method body never releases what the entry's Drop owns. The frame path (`render_surface_clear`) is a single export for acquire -> clear -> submit -> present, the same collapse as the clear pass: a frame API with acquire/present handles and zero drawable operations would be speculative, and M8 reshapes it when draws exist.

use std::any::Any;
use std::ffi::c_void;
use std::ptr;

use buckminster_core::demesne::{object_access_check, with_demesne};
use buckminster_core::ffi::{FfiCode, FfiError, buckminster_export};
use buckminster_core::handle as core_handle;
use buckminster_core::rid::Rid;
use buckminster_webgpu_sys::webgpu as wg;

use crate::handle;
use crate::render::SurfaceCtx;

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

pub(crate) struct SurfaceEntry {
    surface: wg::WGPUSurface,
    config: SurfaceConfig,
    // Pins the native window (an opaque platform object) for the surface's lifetime; held only for its Drop, hence the underscore.
    _keep_alive: Box<dyn Any + Send>,
}
// Raw wgpu handle; internally synchronized by the provider (same justification as RenderCore).
unsafe impl Send for SurfaceEntry {}

// Teardown order is load-bearing: wgpuSurfaceRelease runs in this body, BEFORE the fields (the keep-alive among them) drop -- releasing the keep-alive first could destroy the native window under a live WGPUSurface, the exact use-after-free the keep-alive exists to prevent. Null-guarded: test dummies carry a null surface, and the release fn is not documented null-tolerant.
impl Drop for SurfaceEntry {
    fn drop(&mut self) {
        if !self.surface.is_null() {
            unsafe { wg::wgpuSurfaceRelease(self.surface) };
        }
    }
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

impl SurfaceEntry {
    /// Creates a WGPUSurface on the demesne's instance from raw platform handles. Not an FFI export: the platform host calls this Rust-to-Rust, keeping platform pointers off the FFI entirely. Fail-soft (null handle + log record) when the demesne has no ready render device -- the host attaches surfaces after pumping to Ready, and a surface on a dead instance could never be configured anyway. The keep-alive is dropped with the surface entry (or immediately on the fail-soft path).
    pub(crate) fn create(
        ctx: SurfaceCtx,
        source: SurfaceSource,
        keep_alive: Box<dyn Any + Send>,
    ) -> Option<SurfaceEntry> {
        let Some((_adapter, _device, _queue)) = ctx.ready else {
            log::error!(
                "render_surface_create: demesne {:#x} has no ready render device; returning the null handle",
                ctx.demesne.raw()
            );
            return None;
        };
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
                    wg::wgpuInstanceCreateSurface(ctx.instance, &descriptor)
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
                    wg::wgpuInstanceCreateSurface(ctx.instance, &descriptor)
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
                    wg::wgpuInstanceCreateSurface(ctx.instance, &descriptor)
                }
            }
        };
        if surface.is_null() {
            log::error!(
                "render_surface_create: wgpuInstanceCreateSurface returned null on demesne {:#x}; returning the null handle",
                ctx.demesne.raw()
            );
            return None;
        }
        Some(SurfaceEntry {
            surface,
            config: SurfaceConfig::NeverConfigured,
            _keep_alive: keep_alive,
        })
    }

    /// Configures (or reconfigures, on resize) the surface to the given pixel size, using the surface's preferred format. A zero size parks the surface (the minimized state); frames silently skip until a nonzero reconfigure. Fail-soft when the demesne has no ready render device.
    fn configure(
        &mut self,
        _surface: Rid<handle::Surface>,
        ctx: SurfaceCtx,
        width: u32,
        height: u32,
    ) {
        let Some((adapter, device, _queue)) = ctx.ready else {
            log::error!(
                "render_surface_configure: demesne {:#x} has no ready render device; ignoring",
                ctx.demesne.raw()
            );
            return;
        };
        if width == 0 || height == 0 {
            unsafe { wg::wgpuSurfaceUnconfigure(self.surface) };
            self.config = SurfaceConfig::ZeroSized;
            return;
        }
        // The surface dictates its format: capabilities.formats is preference-ordered, and forcing a format the surface doesn't list is a validation error. freeMembers takes the struct by value and must run (the capability arrays are provider allocations).
        let format = unsafe {
            let mut capabilities = std::mem::zeroed::<wg::WGPUSurfaceCapabilities>();
            let status = wg::wgpuSurfaceGetCapabilities(self.surface, adapter, &mut capabilities);
            if status != wg::WGPUStatus_WGPUStatus_Success || capabilities.formatCount == 0 {
                wg::wgpuSurfaceCapabilitiesFreeMembers(capabilities);
                log::error!(
                    "render_surface_configure: surface capabilities unavailable on demesne {:#x} (status {status}, {} formats); the adapter may not be able to present to this surface",
                    ctx.demesne.raw(),
                    capabilities.formatCount
                );
                // Park rather than leave NeverConfigured: this record is the loud part, and the frame path must not repeat it per frame (SurfaceConfig's comment).
                self.config = SurfaceConfig::Failed;
                return;
            }
            let format = *capabilities.formats;
            wg::wgpuSurfaceCapabilitiesFreeMembers(capabilities);
            format
        };
        unsafe { configure_raw(self.surface, device, format, width, height) };
        self.config = SurfaceConfig::Configured {
            format,
            width,
            height,
        };
    }

    /// Renders one frame: acquires the surface's current texture, clears it to the given color, submits, and presents. Skips the frame -- at debug level, this is normal churn -- when the surface is parked (zero-size), occluded, or mid-resize; a surface that was never configured is a caller bug (error record + skip).
    fn clear(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: SurfaceCtx,
        r: f64,
        g: f64,
        b: f64,
        a: f64,
    ) {
        let Some((_adapter, device, queue)) = ctx.ready else {
            log::error!(
                "render_surface_clear: demesne {:#x} has no ready render device; skipping the frame",
                ctx.demesne.raw()
            );
            return;
        };
        let SurfaceConfig::Configured {
            format,
            width,
            height,
        } = self.config
        else {
            match self.config {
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
            return;
        };
        // Acquire, with one self-heal reconfigure on Outdated. The acquired texture is ReturnedWithOwnership on EVERY status, so each exit path releases a non-null texture. A post-retry failure skips at debug level: the stored size may be stale until the resize event arrives, and frames skipping until then is the intended shape.
        let texture = 'acquire: {
            for attempt in 0..2 {
                let mut surface_texture = unsafe { std::mem::zeroed::<wg::WGPUSurfaceTexture>() };
                unsafe { wg::wgpuSurfaceGetCurrentTexture(self.surface, &mut surface_texture) };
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
                            unsafe { configure_raw(self.surface, device, format, width, height) };
                            continue;
                        }
                        log::debug!(
                            "render_surface_clear: surface {:#x} still outdated after reconfigure; skipping the frame",
                            surface.raw()
                        );
                        return;
                    }
                    wg::WGPUSurfaceGetCurrentTextureStatus_WGPUSurfaceGetCurrentTextureStatus_Timeout => {
                        release_texture();
                        log::debug!(
                            "render_surface_clear: surface {:#x} acquire timed out; skipping the frame",
                            surface.raw()
                        );
                        return;
                    }
                    // vendor: wgpu-native reports occlusion (window minimized/covered) through an extension status value in the standard field; the surface stays valid and the frame just skips.
                    buckminster_webgpu_sys::wgpu_native::WGPUNativeSurfaceGetCurrentTextureStatus_WGPUSurfaceGetCurrentTextureStatus_Occluded => {
                        release_texture();
                        log::debug!(
                            "render_surface_clear: surface {:#x} is occluded; skipping the frame",
                            surface.raw()
                        );
                        return;
                    }
                    _ => {
                        release_texture();
                        // Lost/Error stay loud per frame deliberately: unlike the parked config states, a persisting acquire failure is live breakage that should not fade into a single scrolled-away record.
                        log::error!(
                            "render_surface_clear: surface {:#x} acquire failed with status {status}; skipping the frame",
                            surface.raw()
                        );
                        return;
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
            let present_status = wg::wgpuSurfacePresent(self.surface);
            if present_status != wg::WGPUStatus_WGPUStatus_Success {
                log::error!(
                    "render_surface_clear: present failed with status {present_status} on surface {:#x}",
                    surface.raw()
                );
            }
            wg::wgpuTextureViewRelease(attachment_view);
            wg::wgpuTextureRelease(texture);
        }
    }

    /// Destroys a surface, releasing its GPU object (and the platform keep-alive pinning the native window) immediately rather than at demesne teardown.
    fn destroy(self) {}
}

/// Creates a WGPUSurface on the demesne's instance from raw platform handles. Not an FFI export: the platform host calls this Rust-to-Rust, keeping platform pointers off the FFI entirely. Fail-soft (null handle + log record) when the demesne has no ready render device -- the host attaches surfaces after pumping to Ready, and a surface on a dead instance could never be configured anyway. The keep-alive is dropped with the surface entry (or immediately on the fail-soft path).
pub fn render_surface_create(
    demesne: Rid<core_handle::Demesne>,
    source: SurfaceSource,
    keep_alive: Box<dyn Any + Send>,
) -> Result<Rid<handle::Surface>, FfiError> {
    with_demesne(demesne, |d| {
        object_access_check(d, "render_surface_create")?;
        let Some((registry, ctx)) = crate::render::surface_children(demesne, d) else {
            log::error!(
                "render_surface_create: demesne {:#x} has no render state; returning the null handle",
                demesne.raw()
            );
            return Ok(Rid::NULL);
        };
        let Some(entry) = SurfaceEntry::create(ctx, source, keep_alive) else {
            return Ok(Rid::NULL);
        };
        Ok(registry.insert(entry))
    })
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
        object_access_check(d, "render_surface_configure")?;
        let Some((registry, ctx)) = crate::render::surface_children(demesne, d) else {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_surface_configure: demesne {:#x} has no render state",
                    demesne.raw()
                ),
            ));
        };
        let entry = registry.try_get_mut(surface).map_err(|why| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!("invalid surface handle {:#x}: {why}", surface.raw()),
            )
        })?;
        entry.configure(surface, ctx, width, height);
        Ok(())
    })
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
        object_access_check(d, "render_surface_clear")?;
        let Some((registry, ctx)) = crate::render::surface_children(demesne, d) else {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_surface_clear: demesne {:#x} has no render state",
                    demesne.raw()
                ),
            ));
        };
        let entry = registry.try_get_mut(surface).map_err(|why| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!("invalid surface handle {:#x}: {why}", surface.raw()),
            )
        })?;
        entry.clear(surface, ctx, r, g, b, a);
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
        object_access_check(d, "render_surface_destroy")?;
        let Some((registry, _ctx)) = crate::render::surface_children(demesne, d) else {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_surface_destroy: demesne {:#x} has no render state",
                    demesne.raw()
                ),
            ));
        };
        let entry = registry.remove(surface).map_err(|why| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!("invalid surface handle {:#x}: {why}", surface.raw()),
            )
        })?;
        entry.destroy();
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
            render_surface_create(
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

    // Under nested storage, a demesne whose render init never started has no child registries: methods on it are lifecycle errors, not fail-soft skips -- the null handle fed onward fails hard, per the convention.
    #[test]
    fn configure_and_clear_before_init_are_loud() {
        let demesne = ok(demesne_create(), "demesne create failed");
        let error = render_surface_configure(demesne, Rid::NULL, 64, 64)
            .expect_err("configure without render state must be a lifecycle error");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error = render_surface_clear(demesne, Rid::NULL, 0.0, 0.0, 0.0, 1.0)
            .expect_err("clear without render state must be a lifecycle error");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // A dummy registry entry (null WGPUSurface, unit keep-alive) makes the stale and foreign arms reachable without a live window: every one of those paths errors before touching entry.surface, and the entry Drop null-guards the surface release.
    fn insert_dummy_entry(
        demesne: Rid<core_handle::Demesne>,
        keep_alive: Box<dyn std::any::Any + Send>,
    ) -> Rid<handle::Surface> {
        ok(
            with_demesne(demesne, |d| {
                let (registry, _ctx) = crate::render::surface_children(demesne, d)
                    .expect("a ready demesne has render state");
                Ok(registry.insert(SurfaceEntry {
                    surface: ptr::null_mut(),
                    config: SurfaceConfig::NeverConfigured,
                    _keep_alive: keep_alive,
                }))
            }),
            "dummy entry insert failed",
        )
    }

    fn remove_dummy_entry(demesne: Rid<core_handle::Demesne>, surface: Rid<handle::Surface>) {
        ok(
            with_demesne(demesne, |d| {
                let (registry, _ctx) = crate::render::surface_children(demesne, d)
                    .expect("a ready demesne has render state");
                registry
                    .remove(surface)
                    .expect("the dummy entry was inserted by this test");
                Ok(())
            }),
            "dummy entry removal failed",
        )
    }

    #[test]
    fn stale_handles_on_a_ready_demesne_are_loud() {
        let demesne = ready_demesne();
        let surface = insert_dummy_entry(demesne, Box::new(()));
        remove_dummy_entry(demesne, surface);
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

    // Foreignness is structural under nested storage: the other demesne's registry rejects the handle by allocator id before any entry is touched.
    #[test]
    fn foreign_handles_are_rejected_before_any_use() {
        let owner = ready_demesne();
        let other = ready_demesne();
        let surface = insert_dummy_entry(owner, Box::new(()));
        let error = render_surface_configure(other, surface, 4, 4)
            .expect_err("a foreign handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error = render_surface_clear(other, surface, 0.0, 0.0, 0.0, 1.0)
            .expect_err("a foreign handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error =
            render_surface_destroy(other, surface).expect_err("a foreign handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        // The rejected destroy must not have removed the entry from its real owner.
        remove_dummy_entry(owner, surface);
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

    // A surface left alive at demesne destroy is released by teardown (the entry -- keep-alive included -- drops with the nested registry); the allocator leak report this provokes on stderr is the intended diagnostic for the lazy path.
    #[test]
    fn demesne_teardown_drops_a_live_surface_entry_and_its_keep_alive() {
        let demesne = ready_demesne();
        let (sender, receiver) = mpsc::channel();
        let _surface = insert_dummy_entry(demesne, Box::new(DropProbe(sender)));
        ok(demesne_destroy(demesne), "demesne destroy failed");
        receiver
            .try_recv()
            .expect("the surface entry's keep-alive must drop at demesne teardown");
    }
}
