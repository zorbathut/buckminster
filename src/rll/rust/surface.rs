//! The window surface path: create a WGPUSurface from platform handles, configure it to the window size, and clear-and-present frames. Surface creation is the RLL's one platform-specific seam: the host passes raw handles as data, with an opaque keep-alive pinning the native window, in a `SurfaceSource` through a plain Rust API, so platform pointers never cross the FFI. Init picks the adapter surface-blind (no compatibleSurface hint); on a hybrid-GPU mismatch configuration fails soft with a log record.
//!
//! Same storage, wrapper and Drop discipline as resource.rs. The frame path is a single export (acquire, clear, submit, present), since a frame API with acquire/present handles and no draw operations would be speculative.

use std::any::Any;
use std::ffi::c_void;
use std::ptr;

use buckminster_core::ffi::buckminster_object;
use buckminster_core::rid::Rid;
use buckminster_webgpu_sys::webgpu as wg;

use crate::handle;
use crate::render::{LIVE_CHILD_IMPLIES_READY, SurfaceCtx};

/// Raw platform window handles for [`render_surface_create`], mirroring webgpu.h's WGPUSurfaceSource* chain structs, plus the opaque keep-alive that pins the native window; the platform host maps its windowing library's handles onto these. Built only through the `unsafe` per-platform constructors, since wgpu dereferences the handles. The keep-alive lives as long as the render surface, or drops immediately if creation fails.
pub struct SurfaceSource {
    kind: SurfaceSourceKind,
    keep_alive: Box<dyn Any + Send>,
}

enum SurfaceSourceKind {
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

impl SurfaceSource {
    /// A Wayland surface.
    ///
    /// # Safety
    ///
    /// `display` must be a live `wl_display` and `surface` a live `wl_surface` on it, and `keep_alive` must keep both valid while it lives.
    pub unsafe fn wayland(
        display: *mut c_void,
        surface: *mut c_void,
        keep_alive: Box<dyn Any + Send>,
    ) -> SurfaceSource {
        SurfaceSource {
            kind: SurfaceSourceKind::Wayland { display, surface },
            keep_alive,
        }
    }

    /// An Xlib window.
    ///
    /// # Safety
    ///
    /// `display` must be a live Xlib `Display*` and `window` a live X window id on it, and `keep_alive` must keep both valid while it lives.
    pub unsafe fn xlib(
        display: *mut c_void,
        window: u64,
        keep_alive: Box<dyn Any + Send>,
    ) -> SurfaceSource {
        SurfaceSource {
            kind: SurfaceSourceKind::Xlib { display, window },
            keep_alive,
        }
    }

    /// A Win32 window.
    ///
    /// # Safety
    ///
    /// `hwnd` must be a live `HWND`, and `hinstance` its module's `HINSTANCE` or null (wgpu-native then falls back to `GetModuleHandle`), and `keep_alive` must keep both valid while it lives.
    pub unsafe fn windows_hwnd(
        hinstance: *mut c_void,
        hwnd: *mut c_void,
        keep_alive: Box<dyn Any + Send>,
    ) -> SurfaceSource {
        SurfaceSource {
            kind: SurfaceSourceKind::WindowsHwnd { hinstance, hwnd },
            keep_alive,
        }
    }
}

// NeverConfigured is misuse (loud every frame), ZeroSized parks silently (minimized), and Failed parks at debug level: its configure already logged the error, and repeating it per frame would crash-loop a throw-on-Error sink. A later resize retries the configure.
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
    // Pins the native window for the surface's lifetime.
    _keep_alive: Box<dyn Any + Send>,
}
// Raw wgpu handle; same justification as RenderCore.
unsafe impl Send for SurfaceEntry {}

// The surface must be released before the fields drop: releasing the keep-alive first could destroy the native window under a live WGPUSurface. Null-guarded for test dummies; the release fn is not documented null-tolerant.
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
        // The spec-guaranteed defaults (Fifo vsync).
        alphaMode: wg::WGPUCompositeAlphaMode_WGPUCompositeAlphaMode_Auto,
        presentMode: wg::WGPUPresentMode_WGPUPresentMode_Undefined,
    };
    unsafe { wg::wgpuSurfaceConfigure(surface, &configuration) };
}

/// A window-backed render target. Created through a per-host seam, hence the internal constructor; everything after creation is host-agnostic. Configure follows the window's resize events: the RLL owns the surface, the window module just reports. The C# Destroy is idempotent; a surface left undestroyed is released at demesne teardown with a leak report, so destroy explicitly.
#[buckminster_object(prefix = render_surface, marker = crate::handle::Surface, access = crate::render::surface_children, cs_class)]
impl SurfaceEntry {
    /// Creates a WGPUSurface on the demesne's instance from raw platform handles. Called Rust-to-Rust by the platform host, never over the FFI. Returns the null handle, with the reason logged, when the demesne has no ready render device. The source's keep-alive drops with the surface entry, or immediately on failure.
    #[object(create(rust_only))]
    pub fn create(ctx: SurfaceCtx, source: SurfaceSource) -> Option<SurfaceEntry> {
        let SurfaceSource { kind, keep_alive } = source;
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
        // Each chain struct is a local that lives through the create call, which copies what it needs.
        let surface = unsafe {
            match kind {
                SurfaceSourceKind::Wayland { display, surface } => {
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
                SurfaceSourceKind::Xlib { display, window } => {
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
                SurfaceSourceKind::WindowsHwnd { hinstance, hwnd } => {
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

    /// Configures (or reconfigures, on resize) the surface to the given pixel size in its preferred format. A zero size parks the surface (minimized): frames skip until a nonzero reconfigure.
    #[expect(unused_variables)]
    fn configure(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: SurfaceCtx,
        width: u32,
        height: u32,
    ) {
        let (adapter, device, _queue) = ctx.ready.expect(LIVE_CHILD_IMPLIES_READY);
        if width == 0 || height == 0 {
            unsafe { wg::wgpuSurfaceUnconfigure(self.surface) };
            self.config = SurfaceConfig::ZeroSized;
            return;
        }
        // capabilities.formats is preference-ordered, and a format the surface doesn't list is a validation error. freeMembers must run on every path: the arrays are provider allocations.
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
                // Not NeverConfigured: the frame path must not repeat this record per frame (see SurfaceConfig).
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

    /// Renders one frame: acquires the surface's current texture, clears it to the given color, submits, and presents. Skips the frame quietly when the surface is parked (zero-size), occluded, or mid-resize; a never-configured surface is a caller bug, logged as an error.
    fn clear(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: SurfaceCtx,
        r: f64,
        g: f64,
        b: f64,
        a: f64,
    ) {
        let (_adapter, device, queue) = ctx.ready.expect(LIVE_CHILD_IMPLIES_READY);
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
                // Minimized is normal; stay silent.
                SurfaceConfig::ZeroSized | SurfaceConfig::Configured { .. } => {}
            }
            return;
        };
        // One self-heal reconfigure on Outdated. The texture is ReturnedWithOwnership on every status, so each exit path releases it. A post-retry failure skips quietly: the stored size may be stale until the resize event arrives.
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
                        // Loud per frame: unlike the parked states, a persisting acquire failure is live breakage.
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

    /// Destroys a surface, releasing its GPU object and the native-window keep-alive immediately rather than at demesne teardown.
    #[object(destroy)]
    fn destroy(self) {}
}

// The ready-demesne tests need a WebGPU adapter (CI installs mesa-vulkan-drivers). Real surfaces need a live window, so this covers only the headless-reachable paths.
#[cfg(test)]
#[cfg(not(target_os = "emscripten"))]
mod tests {
    use std::sync::mpsc;

    use buckminster_core::demesne::{demesne_create, demesne_destroy, with_demesne};
    use buckminster_core::ffi::{FfiCode, FfiError};
    use buckminster_core::handle as core_handle;

    use crate::render::{RenderInitStatus, render_init_start, render_pump};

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
            let status = ok(render_pump(demesne), "pump failed");
            assert_ne!(
                status,
                RenderInitStatus::Failed,
                "render init failed while preparing a test demesne"
            );
            if status == RenderInitStatus::Ready {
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

    // No entry exists to pin the window, so the probe must drop before the call returns.
    #[buckminster_test_support::test]
    fn create_without_ready_device_is_null_and_drops_the_keep_alive() {
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_rll::surface"
        });
        let demesne = ok(demesne_create(), "demesne create failed");
        let (sender, receiver) = mpsc::channel();
        let surface = ok(
            render_surface_create(
                demesne,
                // In-crate, bypassing the unsafe constructor: the handles are never read on the no-device path.
                SurfaceSource {
                    kind: SurfaceSourceKind::Xlib {
                        display: ptr::null_mut(),
                        window: 0,
                    },
                    keep_alive: Box::new(DropProbe(sender)),
                },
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

    // A demesne whose render init never started has no child registries, so these are caller-bug errors, per the convention.
    #[buckminster_test_support::test]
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

    // A null-surface dummy entry reaches the stale and foreign arms without a live window; those paths error before touching entry.surface.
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

    #[buckminster_test_support::test]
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

    // The other demesne's registry rejects the handle by allocator id before any entry is touched.
    #[buckminster_test_support::test]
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

    // A null handle fed onward is a caller bug even on a ready demesne, per the convention.
    #[buckminster_test_support::test]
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

    // The allocator leak report this provokes on stderr is expected.
    #[buckminster_test_support::test]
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
