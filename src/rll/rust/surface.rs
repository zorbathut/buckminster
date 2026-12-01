//! The window surface path: create a WGPUSurface from a host's window, configure it to the window size, and clear-and-present frames. Surface creation is the RLL's one platform-specific seam: the host hands over its window as anything implementing raw-window-handle's traits, in a `SurfaceSource` through a plain Rust API, and the RLL maps its handles onto webgpu.h privately, so platform pointers never cross the FFI. Init picks the adapter surface-blind (no compatibleSurface hint); on a hybrid-GPU mismatch configuration fails soft with a log record.
//!
//! Same storage, wrapper and Drop discipline as resource.rs. The frame path is a single export (acquire, clear, submit, present), since a frame API with acquire/present handles and no draw operations would be speculative.

use std::ffi::c_void;
use std::ptr;

use buckminster_core::ffi::buckminster_object;
use buckminster_core::rid::Rid;
use buckminster_webgpu_sys::webgpu as wg;
use raw_window_handle::{HasDisplayHandle, HasWindowHandle, RawDisplayHandle, RawWindowHandle};

use crate::handle;
use crate::render::{LIVE_CHILD_IMPLIES_READY, SurfaceCtx};

// One object-safe name for the window bound, so a single boxed window answers both handle traits.
trait SurfaceWindow: HasWindowHandle + HasDisplayHandle + Send {}
impl<T: HasWindowHandle + HasDisplayHandle + Send> SurfaceWindow for T {}

/// A host window for [`render_surface_create`], owned for the render surface's lifetime. Its handles are read and translated once, at construction, onto webgpu.h's WGPUSurfaceSource* chain structs. The window drops after the render surface releases, or with the source if creation fails.
pub struct SurfaceSource {
    kind: SurfaceSourceKind,
    window: Box<dyn SurfaceWindow>,
}

#[cfg_attr(test, derive(Debug, PartialEq))]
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
    /// Pins `window` for the surface's lifetime and reads its handles now; None, with the reason logged, when they're unavailable or of a flavor the RLL can't present to.
    ///
    /// Call it on the thread that owns the window: some platforms hand out handles only there. The window drops wherever the surface is released, which may be another thread, under the demesne lock.
    pub fn window(
        window: impl HasWindowHandle + HasDisplayHandle + Send + 'static,
    ) -> Option<SurfaceSource> {
        // Handles are read from the boxed window, at the address it keeps until it drops.
        let window: Box<dyn SurfaceWindow> = Box::new(window);
        let kind = surface_source_kind(&*window)?;
        Some(SurfaceSource { kind, window })
    }
}

fn surface_source_kind(window: &dyn SurfaceWindow) -> Option<SurfaceSourceKind> {
    let handles = window.display_handle().and_then(|display| {
        window
            .window_handle()
            .map(|w| (display.as_raw(), w.as_raw()))
    });
    let (display, window_handle) = match handles {
        Ok(pair) => pair,
        Err(error) => {
            log::error!(
                "SurfaceSource::window: the window's handles are unavailable ({error}); no surface can be created for it"
            );
            return None;
        }
    };
    match (display, window_handle) {
        (RawDisplayHandle::Wayland(display), RawWindowHandle::Wayland(surface)) => {
            Some(SurfaceSourceKind::Wayland {
                display: display.display.as_ptr(),
                surface: surface.surface.as_ptr(),
            })
        }
        (RawDisplayHandle::Xlib(display), RawWindowHandle::Xlib(xlib_window)) => {
            let Some(xlib_display) = display.display else {
                log::error!(
                    "SurfaceSource::window: the window reports no Xlib display; no surface can be created for it"
                );
                return None;
            };
            Some(SurfaceSourceKind::Xlib {
                display: xlib_display.as_ptr(),
                // rwh's Xlib window id is c_ulong, which isn't u64 on every target.
                #[allow(clippy::useless_conversion)]
                window: u64::from(xlib_window.window),
            })
        }
        (RawDisplayHandle::Windows(_), RawWindowHandle::Win32(win32)) => {
            Some(SurfaceSourceKind::WindowsHwnd {
                // hinstance may legitimately be absent; wgpu-native falls back to GetModuleHandle on null.
                hinstance: win32
                    .hinstance
                    .map_or(ptr::null_mut(), |value| value.get() as *mut c_void),
                hwnd: win32.hwnd.get() as *mut c_void,
            })
        }
        (display, window_handle) => {
            log::error!(
                "SurfaceSource::window: unsupported handle flavor (display {display:?}, window {window_handle:?}); no surface can be created for it"
            );
            None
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
    // Owned so the handles stay valid for the surface's lifetime; never read again after construction.
    _window: Box<dyn SurfaceWindow>,
}
// Raw wgpu handle; same justification as RenderCore.
unsafe impl Send for SurfaceEntry {}

// The surface must be released before the fields drop: dropping the window first could destroy the native window under a live WGPUSurface. Null-guarded for test dummies; the release fn is not documented null-tolerant.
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
    /// Creates a WGPUSurface on the demesne's instance for the source's window. Called Rust-to-Rust by the platform host, never over the FFI. Returns the null handle, with the reason logged, when the demesne has no ready render device. The window drops when the surface is released, or immediately on failure.
    #[object(create(rust_only))]
    pub fn create(ctx: SurfaceCtx, source: SurfaceSource) -> Option<SurfaceEntry> {
        let SurfaceSource { kind, window } = source;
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
        // SAFETY: `kind` was read from `window`, which the entry owns and drops only after releasing the surface; raw-window-handle's contract is that an object's handles last as long as it does (the reading wgpu's safe create_surface relies on). An X window id is outside that promise: a stale one is an X protocol error, not memory unsafety.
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
            _window: window,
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

    /// Destroys a surface, releasing its GPU object and its hold on the host's window immediately rather than at demesne teardown.
    #[object(destroy)]
    fn destroy(self) {}
}

// The ready-demesne tests need a WebGPU adapter (CI installs mesa-vulkan-drivers). Real surfaces need a live window, so this covers only the headless-reachable paths.
#[cfg(test)]
#[cfg(not(target_os = "emscripten"))]
mod tests {
    use std::num::NonZeroIsize;
    use std::ptr::NonNull;
    use std::sync::mpsc;

    use buckminster_core::demesne::{demesne_create, demesne_destroy, with_demesne};
    use buckminster_core::ffi::{FfiCode, FfiError};
    use buckminster_core::handle as core_handle;
    use raw_window_handle::{
        DisplayHandle, HandleError, RawDisplayHandle, RawWindowHandle, WaylandDisplayHandle,
        WaylandWindowHandle, Win32WindowHandle, WindowHandle, WindowsDisplayHandle,
        XcbDisplayHandle, XcbWindowHandle, XlibDisplayHandle, XlibWindowHandle,
    };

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

    // Its handles wrap dangling pointers, which translation only copies. A fake may reach `create` only on a demesne without a ready device, which fails before any handle is used: on a ready demesne wgpu would dereference them.
    struct FakeWindow {
        display: Option<RawDisplayHandle>,
        window: Option<RawWindowHandle>,
        _probe: Option<DropProbe>,
    }
    // The raw handles are !Send only for their pointers, which nothing dereferences.
    unsafe impl Send for FakeWindow {}

    impl HasDisplayHandle for FakeWindow {
        fn display_handle(&self) -> Result<DisplayHandle<'_>, HandleError> {
            let raw = self.display.ok_or(HandleError::Unavailable)?;
            Ok(unsafe { DisplayHandle::borrow_raw(raw) })
        }
    }

    impl HasWindowHandle for FakeWindow {
        fn window_handle(&self) -> Result<WindowHandle<'_>, HandleError> {
            let raw = self.window.ok_or(HandleError::Unavailable)?;
            Ok(unsafe { WindowHandle::borrow_raw(raw) })
        }
    }

    fn fake_address(address: usize) -> NonNull<c_void> {
        NonNull::new(ptr::without_provenance_mut(address)).expect("fake addresses are nonzero")
    }

    fn fake_xlib_window(probe: Option<DropProbe>) -> FakeWindow {
        FakeWindow {
            display: Some(RawDisplayHandle::Xlib(XlibDisplayHandle::new(
                Some(fake_address(0x1000)),
                0,
            ))),
            window: Some(RawWindowHandle::Xlib(XlibWindowHandle::new(0x42))),
            _probe: probe,
        }
    }

    // Reports its own address as its Wayland surface, so the test sees where the handles were read from. Not zero-sized, so its box is a real allocation with an address of its own.
    struct SelfAddressedWindow(#[allow(dead_code)] u8);

    impl HasDisplayHandle for SelfAddressedWindow {
        fn display_handle(&self) -> Result<DisplayHandle<'_>, HandleError> {
            let raw = RawDisplayHandle::Wayland(WaylandDisplayHandle::new(fake_address(0x1000)));
            Ok(unsafe { DisplayHandle::borrow_raw(raw) })
        }
    }

    impl HasWindowHandle for SelfAddressedWindow {
        fn window_handle(&self) -> Result<WindowHandle<'_>, HandleError> {
            let raw =
                RawWindowHandle::Wayland(WaylandWindowHandle::new(NonNull::from(self).cast()));
            Ok(unsafe { WindowHandle::borrow_raw(raw) })
        }
    }

    #[buckminster_test_support::test]
    fn window_handles_are_read_from_the_boxed_window() {
        let source = SurfaceSource::window(SelfAddressedWindow(0))
            .expect("supported handles must yield a source");
        let SurfaceSourceKind::Wayland { surface, .. } = source.kind else {
            panic!("a Wayland window must translate to the Wayland kind");
        };
        let boxed = ptr::from_ref(&*source.window).cast::<c_void>().cast_mut();
        assert_eq!(surface, boxed);
    }

    fn translated(window: FakeWindow) -> SurfaceSourceKind {
        SurfaceSource::window(window)
            .expect("supported handles must yield a source")
            .kind
    }

    #[buckminster_test_support::test]
    fn window_translates_wayland_handles() {
        let kind = translated(FakeWindow {
            display: Some(RawDisplayHandle::Wayland(WaylandDisplayHandle::new(
                fake_address(0x1000),
            ))),
            window: Some(RawWindowHandle::Wayland(WaylandWindowHandle::new(
                fake_address(0x2000),
            ))),
            _probe: None,
        });
        assert_eq!(
            kind,
            SurfaceSourceKind::Wayland {
                display: fake_address(0x1000).as_ptr(),
                surface: fake_address(0x2000).as_ptr(),
            }
        );
    }

    #[buckminster_test_support::test]
    fn window_translates_xlib_handles() {
        let kind = translated(fake_xlib_window(None));
        assert_eq!(
            kind,
            SurfaceSourceKind::Xlib {
                display: fake_address(0x1000).as_ptr(),
                window: 0x42,
            }
        );
    }

    #[buckminster_test_support::test]
    fn window_translates_win32_handles_with_and_without_an_hinstance() {
        let hwnd = NonZeroIsize::new(0x2000).expect("nonzero");
        let mut with_hinstance = Win32WindowHandle::new(hwnd);
        with_hinstance.hinstance = NonZeroIsize::new(0x1000);
        for (window, hinstance) in [
            (with_hinstance, fake_address(0x1000).as_ptr()),
            (Win32WindowHandle::new(hwnd), ptr::null_mut()),
        ] {
            let kind = translated(FakeWindow {
                display: Some(RawDisplayHandle::Windows(WindowsDisplayHandle::new())),
                window: Some(RawWindowHandle::Win32(window)),
                _probe: None,
            });
            assert_eq!(
                kind,
                SurfaceSourceKind::WindowsHwnd {
                    hinstance,
                    hwnd: fake_address(0x2000).as_ptr(),
                }
            );
        }
    }

    // Each case logs its own reason and must drop the window before returning.
    fn assert_rejected(window: impl FnOnce(DropProbe) -> FakeWindow) {
        let (sender, receiver) = mpsc::channel();
        assert!(
            SurfaceSource::window(window(DropProbe(sender))).is_none(),
            "unusable handles must yield no source"
        );
        receiver
            .try_recv()
            .expect("a rejected window must drop before the constructor returns");
    }

    #[buckminster_test_support::test]
    fn window_with_unavailable_handles_is_rejected() {
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_rll::surface"
        });
        assert_rejected(|probe| FakeWindow {
            display: None,
            window: None,
            _probe: Some(probe),
        });
    }

    #[buckminster_test_support::test]
    fn window_whose_window_handle_fails_after_its_display_resolves_is_rejected() {
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_rll::surface"
        });
        assert_rejected(|probe| FakeWindow {
            window: None,
            ..fake_xlib_window(Some(probe))
        });
    }

    #[buckminster_test_support::test]
    fn window_of_an_unsupported_flavor_is_rejected() {
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_rll::surface"
        });
        assert_rejected(|probe| FakeWindow {
            display: Some(RawDisplayHandle::Xcb(XcbDisplayHandle::new(
                Some(fake_address(0x1000)),
                0,
            ))),
            window: Some(RawWindowHandle::Xcb(XcbWindowHandle::new(
                std::num::NonZeroU32::new(0x42).expect("nonzero"),
            ))),
            _probe: Some(probe),
        });
    }

    #[buckminster_test_support::test]
    fn window_without_an_xlib_display_is_rejected() {
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_rll::surface"
        });
        assert_rejected(|probe| FakeWindow {
            display: Some(RawDisplayHandle::Xlib(XlibDisplayHandle::new(None, 0))),
            ..fake_xlib_window(Some(probe))
        });
    }

    // No entry exists to pin the window, so the probe must drop before the call returns.
    #[buckminster_test_support::test]
    fn create_without_ready_device_is_null_and_drops_the_window() {
        log.expect(log::Level::Error, |record| {
            record.target == "buckminster_rll::surface"
        });
        let demesne = ok(demesne_create(), "demesne create failed");
        let (sender, receiver) = mpsc::channel();
        let source = SurfaceSource::window(fake_xlib_window(Some(DropProbe(sender))))
            .expect("supported handles must yield a source");
        let surface = ok(
            render_surface_create(demesne, source),
            "surface create errored instead of fail-softing",
        );
        assert!(
            surface.is_null(),
            "a demesne with no render device must yield the null handle"
        );
        receiver
            .try_recv()
            .expect("the window must drop on the fail-soft path");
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
        window: FakeWindow,
    ) -> Rid<handle::Surface> {
        ok(
            with_demesne(demesne, |d| {
                let (registry, _ctx) = crate::render::surface_children(demesne, d)
                    .expect("a ready demesne has render state");
                Ok(registry.insert(SurfaceEntry {
                    surface: ptr::null_mut(),
                    config: SurfaceConfig::NeverConfigured,
                    _window: Box::new(window),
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
        let surface = insert_dummy_entry(demesne, fake_xlib_window(None));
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
        let surface = insert_dummy_entry(owner, fake_xlib_window(None));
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
    fn demesne_teardown_drops_a_live_surface_entry_and_its_window() {
        let demesne = ready_demesne();
        let (sender, receiver) = mpsc::channel();
        let _surface = insert_dummy_entry(demesne, fake_xlib_window(Some(DropProbe(sender))));
        ok(demesne_destroy(demesne), "demesne destroy failed");
        receiver
            .try_recv()
            .expect("the surface entry's window must drop at demesne teardown");
    }
}
