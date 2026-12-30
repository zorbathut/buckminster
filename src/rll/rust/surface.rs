//! The window surface path: create a WGPUSurface from a host's window, configure it, and hand out each frame's texture to render into and present. Surface creation is the RLL's one platform-specific seam: the host hands over its window as anything implementing raw-window-handle's traits (on macOS with the CAMetalLayer it made for it, since AppKit's handles name only a view, and on iOS that layer alone), in a `SurfaceSource` through a plain Rust API, and the RLL maps its handles onto webgpu.h privately, so platform pointers never cross the FFI (but for Android's, whose window C# holds: host-android's `android_activity_window_given`). Init picks the adapter surface-blind (no compatibleSurface hint); on a hybrid-GPU mismatch the surface offers no capabilities, and configuring it fails External.
//!
//! Same storage, wrapper and Drop discipline as resource.rs. The frame protocol is webgpu.h's: GetCurrentTexture, render, Present, then release (Destroy) the frame texture.

use std::ffi::c_void;
use std::ptr;
#[cfg(not(target_os = "emscripten"))]
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Weak};

use buckminster_core::demesne::{demesnes_owned_here, with_demesne};
use buckminster_core::ffi::{CallScope, FfiCode, FfiError, buckminster_export, buckminster_object};
use buckminster_core::rid::{Rid, RidAllocator};
use buckminster_webgpu_sys::webgpu as wg;
use raw_window_handle::{HasDisplayHandle, HasWindowHandle, RawDisplayHandle, RawWindowHandle};

use crate::handle;
use crate::render::{DeviceCtx, DeviceScope, state_mut, surface_children};
use crate::resource::{ReadbackNames, ReadbackSlot, RenderReadbackStatus, TextureEntry};
use crate::vocab::{
    RenderSurfaceConfiguration, RenderTextureFormat, no_label, texture_usage_to_wgpu,
};

// One object-safe name for the window bound, so a single boxed window answers both handle traits.
trait SurfaceWindow: HasWindowHandle + HasDisplayHandle + Send {}
impl<T: HasWindowHandle + HasDisplayHandle + Send> SurfaceWindow for T {}

/// A host window for [`render_surface_create`]: a native window, owned for the render surface's lifetime, or on web a page canvas. Its handles are read and translated once, at construction, onto webgpu.h's WGPUSurfaceSource* chain structs. A native window drops after the render surface releases, or with the source if creation fails.
pub struct SurfaceSource {
    kind: SurfaceSourceKind,
    // None for a canvas, which the page owns and a selector names: nothing to keep alive.
    window: Option<Box<dyn SurfaceWindow>>,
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
    AndroidNativeWindow {
        window: *mut c_void,
    },
    Offscreen,
    Windowless,
    // The CAMetalLayer the host made for its window, held until the surface is created from it: AppKit's and UIKit's handles name a view, which webgpu.h can't take.
    #[cfg(any(target_os = "macos", target_os = "ios"))]
    MetalLayer {
        layer: raw_window_metal::Layer,
    },
    #[cfg(target_os = "emscripten")]
    Canvas {
        // NUL-terminated as well as length-bounded: emdawnwebgpu ignores the string view's length and reads the selector as a C string, so without the NUL its canvas lookup reads past the end into whatever the heap holds, and finds the canvas only when the next byte happens to be zero.
        selector: std::ffi::CString,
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
        Some(SurfaceSource {
            kind,
            window: Some(window),
        })
    }

    /// A macOS window's CAMetalLayer, which webgpu.h takes where AppKit's handles name only a view, made by the host on the main thread: `window` is pinned for the surface's lifetime as [`SurfaceSource::window`] pins it.
    #[cfg(target_os = "macos")]
    pub fn metal_layer(
        layer: raw_window_metal::Layer,
        window: impl HasWindowHandle + HasDisplayHandle + Send + 'static,
    ) -> SurfaceSource {
        SurfaceSource {
            kind: SurfaceSourceKind::MetalLayer { layer },
            window: Some(Box::new(window)),
        }
    }

    /// The CAMetalLayer of an iOS app's view, made by the host on the main thread. No window is pinned for it: the system owns the app's, and the surface keeps the layer.
    #[cfg(target_os = "ios")]
    pub fn layer(layer: raw_window_metal::Layer) -> SurfaceSource {
        SurfaceSource {
            kind: SurfaceSourceKind::MetalLayer { layer },
            window: None,
        }
    }

    /// No window: the surface renders into a texture of its own, made at each Configure, which test support reads back (`render_surface_capture_start`). For a test platform that has no display; a product host presents to a window.
    pub fn offscreen() -> SurfaceSource {
        SurfaceSource {
            kind: SurfaceSourceKind::Offscreen,
            window: None,
        }
    }

    /// A window whose native window is gone for the moment (`render_surface_window_release`), so a game can make its surface at any time, its app in the background included: it starts out skipping frames, and presents once `render_surface_window_return` hands it a window. Until then it offers what every surface of the platform does.
    pub fn windowless() -> SurfaceSource {
        SurfaceSource {
            kind: SurfaceSourceKind::Windowless,
            window: None,
        }
    }

    /// The page canvas a CSS selector names (e.g. "#buckminster-window-1"), for the web host. Not raw-window-handle's WebCanvas, which identifies canvases the wasm-bindgen way and carries no selector, the one thing the web provider takes. A canvas the page hands to a worker reaches it an event-loop turn after the window is made, so the surface may be made before its canvas has arrived, and is then created when it does. Fails on a selector holding a NUL byte, which the provider would cut short.
    #[cfg(target_os = "emscripten")]
    pub fn canvas(selector: &str) -> Result<SurfaceSource, FfiError> {
        let selector = std::ffi::CString::new(selector).map_err(|_| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!("render surface canvas: selector {selector:?} holds a NUL byte"),
            )
        })?;
        Ok(SurfaceSource {
            kind: SurfaceSourceKind::Canvas { selector },
            window: None,
        })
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
        (RawDisplayHandle::Android(_), RawWindowHandle::AndroidNdk(android)) => {
            Some(SurfaceSourceKind::AndroidNativeWindow {
                window: android.a_native_window.as_ptr(),
            })
        }
        #[cfg(target_os = "macos")]
        (RawDisplayHandle::AppKit(_), RawWindowHandle::AppKit(_)) => {
            log::error!(
                "SurfaceSource::window: an AppKit window names only a view, which webgpu.h can't take; make its CAMetalLayer on the main thread and pass it with SurfaceSource::metal_layer"
            );
            None
        }
        (display, window_handle) => {
            log::error!(
                "SurfaceSource::window: unsupported handle flavor (display {display:?}, window {window_handle:?}); no surface can be created for it"
            );
            None
        }
    }
}

// The surface's last frame. A frame is out between GetCurrentTexture and Present (wgpu refuses a second acquire, and a present with nothing acquired). Its texture's liveness is read through the token the frame's TextureEntry holds, never set by a destroy hook, so however the texture went, the next call sees it.
enum Frame {
    None,
    Out(Weak<()>),
    Presented(Weak<()>),
    // Destroyed unpresented, already reported. Natively its swapchain image never comes back (wgpu-native's release discards without returning it; two abandons exhaust lavapipe's swapchain), so the next acquire recreates the swapchain first.
    Abandoned,
}

// Where a surface's configuration stands: never configured (acquiring is a caller bug), parked at zero size (minimized: frames skip quietly), or configured.
#[derive(Clone, Copy)]
enum SurfaceConfig {
    NeverConfigured,
    ZeroSized,
    // `format` is what frames report and view as; `base` is what the surface is configured with, which differs only for an sRGB sibling the surface doesn't list (then `format` is its view format).
    Configured {
        format: wg::WGPUTextureFormat,
        base: wg::WGPUTextureFormat,
        usage: wg::WGPUTextureUsage,
        width: u32,
        height: u32,
    },
}

#[cfg(target_os = "emscripten")]
unsafe extern "C" {
    // src/rll/js/library_buckminster_rll.js.
    fn buckminster_rll_canvas_found(selector: *const std::ffi::c_char) -> bool;
}

// Whether the canvas `selector` names is reachable from this thread, the condition for making its surface.
#[cfg(target_os = "emscripten")]
fn canvas_found(selector: &std::ffi::CStr) -> bool {
    unsafe { buckminster_rll_canvas_found(selector.as_ptr()) }
}

#[cfg(target_os = "emscripten")]
fn canvas_surface(instance: wg::WGPUInstance, selector: &std::ffi::CStr) -> wg::WGPUSurface {
    use buckminster_webgpu_sys::emscripten as em;
    let mut chained = em::WGPUEmscriptenSurfaceSourceCanvasHTMLSelector {
        chain: wg::WGPUChainedStruct {
            next: ptr::null_mut(),
            sType: em::WGPUSType_EmscriptenSurfaceSourceCanvasHTMLSelector,
        },
        selector: wg::WGPUStringView {
            data: selector.as_ptr(),
            length: selector.to_bytes().len(),
        },
    };
    let descriptor = wg::WGPUSurfaceDescriptor {
        nextInChain: &raw mut chained.chain,
        label: no_label(),
    };
    unsafe { wg::wgpuInstanceCreateSurface(instance, &descriptor) }
}

// What a surface's first successful present logs after its handle, once per surface: a sentinel tooling matches as the evidence a project drew (tools/lib/websmoke.py FIRST_PRESENT, pinned to this by projectsmoke_test), so changing it means changing that. A loading frame (`present_loading`) isn't that evidence, and doesn't count. On web, where Present only ends the frame, it means the first frame was submitted.
const FIRST_PRESENT: &str = "presented its first frame";

// What a surface presents through.
enum Backing {
    // A window's or a canvas's WGPUSurface. Null only in test dummies.
    Surface(wg::WGPUSurface),
    // A canvas surface's selector while its canvas hasn't reached this thread (SurfaceSource::canvas): the surface is created when it arrives, at the first acquire after, and configured with the configuration the entry stored meanwhile; until then acquires skip their frames. Capabilities don't wait for it (`capabilities`).
    #[cfg(target_os = "emscripten")]
    PendingCanvas(std::ffi::CString),
    // The native window is gone (render_surface_window_release), or wasn't there yet (SurfaceSource::windowless): acquires skip their frames, and a Configure is stored for the next window (render_surface_window_return).
    Windowless,
    // No window (SurfaceSource::offscreen): frames render into a texture the entry owns.
    Offscreen(OffscreenImage),
}

// An offscreen surface's one image. Each frame hands out the same texture, so a frame starts with the last one's contents, which a real swapchain doesn't promise; one image is enough to capture the last presented frame exactly, since a capture's copy is queued after that frame's submit and before the next one's.
struct OffscreenImage {
    // Made at each nonzero Configure, with CopySrc added for capture; None until then and while parked.
    texture: Option<OffscreenTexture>,
    // Whether the texture holds a presented frame: set by Present, cleared by an acquire (the frame being drawn isn't presented yet) and by Configure (a new image).
    presented: bool,
    // Whether that frame is a loading one (`present_loading`).
    presented_loading: bool,
    capture: ReadbackSlot,
}

struct OffscreenTexture(wg::WGPUTexture);

impl Drop for OffscreenTexture {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe { wg::wgpuTextureRelease(self.0) };
        }
    }
}

impl OffscreenImage {
    // No image yet: configuring makes one.
    fn empty() -> OffscreenImage {
        OffscreenImage {
            texture: None,
            presented: false,
            presented_loading: false,
            capture: ReadbackSlot::new(&SURFACE_CAPTURE),
        }
    }
}

const SURFACE_CAPTURE: ReadbackNames = ReadbackNames {
    subject: "this surface",
    status: "CaptureStatus",
    none: "no capture of this surface is in flight (none was started, or a Configure since ended it)",
};

// What an offscreen surface offers: RGBA8 alone, its sRGB-encoding form first, and the usages of an ordinary render target. Fixed, since there is no display to ask; desktop surfaces usually prefer BGRA (ARCHITECTURE "Hosts behave alike").
const OFFSCREEN_FORMATS: [wg::WGPUTextureFormat; 2] = [
    wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8UnormSrgb,
    wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8Unorm,
];
const OFFSCREEN_USAGES: wg::WGPUTextureUsage = wg::WGPUTextureUsage_RenderAttachment
    | wg::WGPUTextureUsage_TextureBinding
    | wg::WGPUTextureUsage_CopySrc
    | wg::WGPUTextureUsage_CopyDst;

// What a surface that never had a window offers until it has: the formats every Metal layer, or every Android surface, can take, sRGB-encoding form first, and the one usage every surface has.
#[cfg(target_vendor = "apple")]
const WINDOWLESS_FORMATS: [wg::WGPUTextureFormat; 2] = [
    wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8UnormSrgb,
    wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8Unorm,
];
#[cfg(not(target_vendor = "apple"))]
const WINDOWLESS_FORMATS: [wg::WGPUTextureFormat; 2] = [
    wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8UnormSrgb,
    wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8Unorm,
];
const WINDOWLESS_USAGES: wg::WGPUTextureUsage = wg::WGPUTextureUsage_RenderAttachment;

pub(crate) struct SurfaceEntry {
    backing: Backing,
    // What the surface last said it offers (`capabilities`), which a windowless one has no window to ask.
    offered: Option<(Vec<wg::WGPUTextureFormat>, wg::WGPUTextureUsage)>,
    config: SurfaceConfig,
    frame: Frame,
    // A presented frame's texture still alive at the next acquire is reported once per surface: it leaks every frame, so once is the signal and more is noise.
    frame_leak_reported: bool,
    // Consecutive acquires that found the surface lost, since the last good one (saturating).
    lost_streak: u32,
    // Whether FIRST_PRESENT was logged.
    first_present_logged: bool,
    // The Metal layer the backing presents to, whose color space each configuration sets (layer_color_space_set). None for a backing without one. Before `_window`, so it goes first, as in the host.
    #[cfg(any(target_os = "macos", target_os = "ios"))]
    metal_layer: Option<raw_window_metal::Layer>,
    // Owned so the handles stay valid for as long as the backing presents to them; never read again after that is made. None for a canvas, and while the window is gone.
    _window: Option<Box<dyn SurfaceWindow>>,
}
// Raw wgpu handle; same justification as RenderCore.
unsafe impl Send for SurfaceEntry {}

// The surface must be released before the fields drop: dropping the window first could destroy the native window under a live WGPUSurface. Null-guarded for test dummies; the release fn is not documented null-tolerant.
impl Drop for SurfaceEntry {
    fn drop(&mut self) {
        self.release_raw();
    }
}

// Color is linear until the one encode to the display (ARCHITECTURE "Color"), so a surface presents through an sRGB-encoding format wherever it can. A browser canvas offers only unorm formats, and a desktop surface may too, so the RLL offers each 8-bit unorm format's sRGB sibling as well, ahead of it unless the surface lists the sibling itself; a surface configured with a sibling it doesn't list is configured with the unorm base plus the sibling as its view format, with frames reporting and viewing as the sibling. The bytes are identical either way; only the encoding on write differs.
fn srgb_sibling(format: wg::WGPUTextureFormat) -> Option<wg::WGPUTextureFormat> {
    match format {
        wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8Unorm => {
            Some(wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8UnormSrgb)
        }
        wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8Unorm => {
            Some(wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8UnormSrgb)
        }
        _ => None,
    }
}

// The unorm format an sRGB-encoding surface format views; None for any other format.
fn srgb_base(format: wg::WGPUTextureFormat) -> Option<wg::WGPUTextureFormat> {
    match format {
        wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8UnormSrgb => {
            Some(wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8Unorm)
        }
        wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8UnormSrgb => {
            Some(wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8Unorm)
        }
        _ => None,
    }
}

// The formats a surface can be configured with, in its preference order: its native formats, each unorm one preceded by the sRGB sibling the surface doesn't list itself.
fn formats_offered(native: &[wg::WGPUTextureFormat]) -> Vec<wg::WGPUTextureFormat> {
    native
        .iter()
        .flat_map(|&format| {
            srgb_sibling(format)
                .filter(|sibling| !native.contains(sibling))
                .into_iter()
                .chain([format])
        })
        .collect()
}

// The first sRGB-encoding format on offer that the RLL's vocabulary has.
fn format_preferred(offered: &[wg::WGPUTextureFormat]) -> Option<RenderTextureFormat> {
    offered
        .iter()
        .filter(|format| srgb_base(**format).is_some())
        .find_map(|format| RenderTextureFormat::from_wgpu(*format))
}

// What configuring `requested` configures the surface with: the format itself when native, else the unorm base with `requested` as its one view format; None when the surface can't present it.
fn format_configured(
    native: &[wg::WGPUTextureFormat],
    requested: wg::WGPUTextureFormat,
) -> Option<(wg::WGPUTextureFormat, Option<wg::WGPUTextureFormat>)> {
    if native.contains(&requested) {
        return Some((requested, None));
    }
    srgb_base(requested)
        .filter(|base| native.contains(base))
        .map(|base| (base, Some(requested)))
}

// The view format a stored configuration was made with: the format itself when the surface was configured with its base (format_configured).
fn stored_view_format(
    format: wg::WGPUTextureFormat,
    base: wg::WGPUTextureFormat,
) -> Option<wg::WGPUTextureFormat> {
    (base != format).then_some(format)
}

unsafe fn configure_raw(
    surface: wg::WGPUSurface,
    device: wg::WGPUDevice,
    format: wg::WGPUTextureFormat,
    view_format: Option<wg::WGPUTextureFormat>,
    usage: wg::WGPUTextureUsage,
    width: u32,
    height: u32,
) {
    let view_formats = view_format.as_slice();
    let configuration = wg::WGPUSurfaceConfiguration {
        nextInChain: ptr::null_mut(),
        device,
        format,
        usage,
        width,
        height,
        viewFormatCount: view_formats.len(),
        viewFormats: view_formats.as_ptr(),
        // The spec-guaranteed defaults (Fifo vsync).
        alphaMode: wg::WGPUCompositeAlphaMode_WGPUCompositeAlphaMode_Auto,
        presentMode: wg::WGPUPresentMode_WGPUPresentMode_Undefined,
    };
    unsafe { wg::wgpuSurfaceConfigure(surface, &configuration) };
}

// Tells `layer` what the numbers a surface of `format` presents mean: colors on sRGB's primaries (ARCHITECTURE "Color"), encoded but in a float format, which is linear and unbounded. A layer that names no color space isn't color-matched, so a Display P3 screen may show the same numbers as its own, more saturated colors, and wgpu leaves it unnamed before version 30 (WAITING.md "wgpu Metal: the layer's color space is left unset").
#[cfg(any(target_os = "macos", target_os = "ios"))]
fn layer_color_space_set(layer: &raw_window_metal::Layer, format: wg::WGPUTextureFormat) {
    use objc2_core_graphics::{CGColorSpace, kCGColorSpaceExtendedLinearSRGB, kCGColorSpaceSRGB};
    // SAFETY: the pointer is the CAMetalLayer `layer` retains, and the names are constants of the system's.
    let (layer, name) = unsafe {
        (
            layer
                .as_ptr()
                .cast::<objc2_quartz_core::CAMetalLayer>()
                .as_ref(),
            match format {
                wg::WGPUTextureFormat_WGPUTextureFormat_RGBA16Float => {
                    kCGColorSpaceExtendedLinearSRGB
                }
                _ => kCGColorSpaceSRGB,
            },
        )
    };
    let space = CGColorSpace::with_name(Some(name)).expect("a color space every Apple system has");
    layer.setColorspace(Some(&space));
}

// What presents to a source's window, or None, with the reason logged, when the provider makes nothing of it. `kind` must have been read from a window that is still alive.
fn backing_from_source(ctx: DeviceCtx, kind: SurfaceSourceKind, call: &str) -> Option<Backing> {
    let descriptor_label = no_label();
    // SAFETY: `kind` was read from the source's window, which the entry owns and drops only after releasing the surface; raw-window-handle's contract is that an object's handles last as long as it does (the reading wgpu's safe create_surface relies on). An X window id is outside that promise: a stale one is an X protocol error, not memory unsafety.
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
            SurfaceSourceKind::AndroidNativeWindow { window } => {
                let mut chained = wg::WGPUSurfaceSourceAndroidNativeWindow {
                    chain: wg::WGPUChainedStruct {
                        next: ptr::null_mut(),
                        sType: wg::WGPUSType_WGPUSType_SurfaceSourceAndroidNativeWindow,
                    },
                    window,
                };
                let descriptor = wg::WGPUSurfaceDescriptor {
                    nextInChain: &raw mut chained.chain,
                    label: descriptor_label,
                };
                wg::wgpuInstanceCreateSurface(ctx.instance, &descriptor)
            }
            #[cfg(any(target_os = "macos", target_os = "ios"))]
            SurfaceSourceKind::MetalLayer { layer } => {
                let mut chained = wg::WGPUSurfaceSourceMetalLayer {
                    chain: wg::WGPUChainedStruct {
                        next: ptr::null_mut(),
                        sType: wg::WGPUSType_WGPUSType_SurfaceSourceMetalLayer,
                    },
                    // The layer value lives through the create call, which retains the layer.
                    layer: layer.as_ptr().as_ptr(),
                };
                let descriptor = wg::WGPUSurfaceDescriptor {
                    nextInChain: &raw mut chained.chain,
                    label: descriptor_label,
                };
                wg::wgpuInstanceCreateSurface(ctx.instance, &descriptor)
            }
            SurfaceSourceKind::Windowless => return Some(Backing::Windowless),
            SurfaceSourceKind::Offscreen => {
                return Some(Backing::Offscreen(OffscreenImage::empty()));
            }
            #[cfg(target_os = "emscripten")]
            SurfaceSourceKind::Canvas { selector } => {
                if !canvas_found(&selector) {
                    return Some(Backing::PendingCanvas(selector));
                }
                canvas_surface(ctx.instance, &selector)
            }
        }
    };
    if surface.is_null() {
        log::error!(
            "{call}: wgpuInstanceCreateSurface returned null on demesne {:#x}; the surface has nothing to present to",
            ctx.demesne.raw()
        );
        return None;
    }
    Some(Backing::Surface(surface))
}

impl SurfaceEntry {
    fn new(backing: Backing, window: Option<Box<dyn SurfaceWindow>>) -> SurfaceEntry {
        SurfaceEntry {
            backing,
            offered: None,
            config: SurfaceConfig::NeverConfigured,
            frame: Frame::None,
            frame_leak_reported: false,
            lost_streak: 0,
            first_present_logged: false,
            _window: window,
            #[cfg(any(target_os = "macos", target_os = "ios"))]
            metal_layer: None,
        }
    }

    // The entry of a surface presenting to `source`'s window, or None, with the reason logged, when the provider makes nothing of it.
    fn from_source(ctx: DeviceCtx, source: SurfaceSource, call: &str) -> Option<SurfaceEntry> {
        let SurfaceSource { kind, window } = source;
        #[cfg(any(target_os = "macos", target_os = "ios"))]
        let metal_layer = match &kind {
            SurfaceSourceKind::MetalLayer { layer } => Some(layer.clone()),
            _ => None,
        };
        let backing = backing_from_source(ctx, kind, call)?;
        #[cfg_attr(not(any(target_os = "macos", target_os = "ios")), expect(unused_mut))]
        let mut entry = SurfaceEntry::new(backing, window);
        #[cfg(any(target_os = "macos", target_os = "ios"))]
        {
            entry.metal_layer = metal_layer;
        }
        Some(entry)
    }

    fn release_raw(&self) {
        if let Backing::Surface(surface) = self.backing
            && !surface.is_null()
        {
            unsafe { wg::wgpuSurfaceRelease(surface) };
        }
    }

    // Lets go of the native window, keeping the configuration for the next. Nothing for a surface without one.
    fn window_release(&mut self, surface: Rid<handle::Surface>, ctx: DeviceCtx) {
        // The window goes whatever the frame's state, so a frame still out is reported here and its Present fails.
        if let Err(error) = self.frame_settle(surface, "render_surface_window_release") {
            log::error!("{}", error.message);
        }
        self.frame = Frame::None;
        if let Backing::Windowless = self.backing {
            return;
        }
        // Nothing submitted may still be drawing to the window once it is gone.
        wait_idle(
            ctx.instance,
            ctx.live().queue,
            "render_surface_window_release",
        );
        self.release_raw();
        self.backing = Backing::Windowless;
        #[cfg(any(target_os = "macos", target_os = "ios"))]
        {
            self.metal_layer = None;
        }
        self._window = None;
    }

    // Presents to `source`'s window from here on, configured as before; on failure the surface stays without one.
    fn window_return(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
        source: SurfaceSource,
    ) -> Result<(), FfiError> {
        const CALL: &str = "render_surface_window_return";
        let gpu = ctx.live();
        if !matches!(self.backing, Backing::Windowless) {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{CALL}: surface {:#x} still has its window; release that one first",
                    surface.raw()
                ),
            ));
        }
        let Some(mut next) = SurfaceEntry::from_source(ctx, source, CALL) else {
            return Err(FfiError::new(
                FfiCode::External,
                format!(
                    "{CALL}: no surface could be made for surface {:#x}'s new window",
                    surface.raw()
                ),
            ));
        };
        let (native, usages) = next.capabilities(gpu.adapter, CALL)?;
        if let SurfaceConfig::Configured {
            format,
            base,
            usage,
            ..
        } = &mut self.config
        {
            // Asked again, since this window may offer the format another way than the last did.
            let configured = format_configured(&native, *format);
            let Some((next_base, _)) = configured.filter(|_| *usage & !usages == 0) else {
                return Err(FfiError::new(
                    FfiCode::External,
                    format!(
                        "{CALL}: surface {:#x}'s new window can't take its configuration (format {format:?} and usage {usage:#x}; it offers {native:?} and {usages:#x})",
                        surface.raw()
                    ),
                ));
            };
            *base = next_base;
        }
        // Swapped, so next drops with this entry's windowless backing.
        std::mem::swap(&mut self.backing, &mut next.backing);
        std::mem::swap(&mut self._window, &mut next._window);
        #[cfg(any(target_os = "macos", target_os = "ios"))]
        std::mem::swap(&mut self.metal_layer, &mut next.metal_layer);
        self.offered = next.offered.take();
        self.lost_streak = 0;
        self.configure_backing(gpu.device);
        Ok(())
    }

    // Makes a pending canvas's surface if its canvas has arrived, configured as the entry is; false while it hasn't.
    #[cfg(target_os = "emscripten")]
    fn arrive(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
        call: &str,
    ) -> Result<bool, FfiError> {
        let Backing::PendingCanvas(selector) = &self.backing else {
            return Ok(true);
        };
        if !canvas_found(selector) {
            return Ok(false);
        }
        let created = canvas_surface(ctx.instance, selector);
        if created.is_null() {
            return Err(FfiError::new(
                FfiCode::External,
                format!(
                    "{call}: surface {:#x}'s canvas {:?} arrived, but wgpuInstanceCreateSurface returned null for it",
                    surface.raw(),
                    selector
                ),
            ));
        }
        self.backing = Backing::Surface(created);
        self.configure_backing(ctx.live().device);
        Ok(true)
    }

    // Gives the backing the configuration the entry stores. Nothing to do for one that isn't configured, or for one with no window or canvas yet, which is configured when that arrives.
    fn configure_backing(&mut self, device: wg::WGPUDevice) {
        let SurfaceConfig::Configured {
            format,
            base,
            usage,
            width,
            height,
        } = self.config
        else {
            return;
        };
        let view_format = stored_view_format(format, base);
        #[cfg(any(target_os = "macos", target_os = "ios"))]
        if let Some(layer) = &self.metal_layer {
            layer_color_space_set(layer, format);
        }
        match &mut self.backing {
            Backing::Surface(raw) => unsafe {
                configure_raw(*raw, device, base, view_format, usage, width, height)
            },
            #[cfg(target_os = "emscripten")]
            Backing::PendingCanvas(_) => {}
            Backing::Windowless => {}
            Backing::Offscreen(image) => {
                let view_formats = view_format.as_slice();
                let descriptor = wg::WGPUTextureDescriptor {
                    nextInChain: ptr::null_mut(),
                    label: no_label(),
                    usage: usage | wg::WGPUTextureUsage_CopySrc,
                    dimension: wg::WGPUTextureDimension_WGPUTextureDimension_2D,
                    size: wg::WGPUExtent3D {
                        width,
                        height,
                        depthOrArrayLayers: 1,
                    },
                    format: base,
                    mipLevelCount: 1,
                    sampleCount: 1,
                    viewFormatCount: view_formats.len(),
                    viewFormats: view_formats.as_ptr(),
                };
                // A new image, so neither the last presented frame nor a capture of it carries over.
                *image = OffscreenImage {
                    texture: Some(OffscreenTexture(unsafe {
                        wg::wgpuDeviceCreateTexture(device, &descriptor)
                    })),
                    ..OffscreenImage::empty()
                };
            }
        }
    }

    // Present and PresentLoading, the export `call`.
    fn present_frame(
        &mut self,
        surface: Rid<handle::Surface>,
        call: &str,
        loading: bool,
    ) -> Result<(), FfiError> {
        let token = match &self.frame {
            Frame::Out(token) if token.strong_count() > 0 => token.clone(),
            Frame::Out(_) => {
                // This failure is the abandoned frame's report; the next acquire recovers without reporting it again.
                self.frame = Frame::Abandoned;
                return Err(FfiError::new(
                    FfiCode::InvalidArgument,
                    format!(
                        "{call}: surface {:#x}'s frame was destroyed before Present; destroy a frame's texture only after presenting it",
                        surface.raw()
                    ),
                ));
            }
            _ => {
                return Err(FfiError::new(
                    FfiCode::InvalidArgument,
                    format!(
                        "{call}: surface {:#x} has no frame out; GetCurrentTexture first",
                        surface.raw()
                    ),
                ));
            }
        };
        self.frame = Frame::Presented(token);
        if let Backing::Offscreen(image) = &mut self.backing {
            image.presented = true;
            image.presented_loading = loading;
        }
        // The browser presents a canvas's frame itself when the animation-frame task that rendered it returns; emdawnwebgpu aborts on an explicit present. So on web, Present only ends the frame.
        #[cfg(not(target_os = "emscripten"))]
        if let Backing::Surface(raw) = self.backing {
            let status = unsafe { wg::wgpuSurfacePresent(raw) };
            if status != wg::WGPUStatus_WGPUStatus_Success {
                return Err(FfiError::new(
                    FfiCode::External,
                    format!(
                        "{call}: present failed with status {status} on surface {:#x}",
                        surface.raw()
                    ),
                ));
            }
        }
        if !loading && !self.first_present_logged {
            self.first_present_logged = true;
            log::info!("{call}: surface {:#x} {FIRST_PRESENT}", surface.raw());
        }
        Ok(())
    }

    // An offscreen surface's image; refuses a window's surface, which test support has no business reading.
    fn offscreen(
        &mut self,
        surface: Rid<handle::Surface>,
        call: &str,
    ) -> Result<&mut OffscreenImage, FfiError> {
        match &mut self.backing {
            Backing::Offscreen(image) => Ok(image),
            Backing::Windowless => Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{call}: surface {:#x} has no window at the moment, so it has no frame to capture",
                    surface.raw()
                ),
            )),
            _ => Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{call}: surface {:#x} presents to a window; only an offscreen surface can be captured",
                    surface.raw()
                ),
            )),
        }
    }

    // The WGPUSurface of a backing that has one by now: a window's, or a canvas's once it arrived.
    fn surface_raw(&self) -> wg::WGPUSurface {
        match &self.backing {
            Backing::Surface(surface) => *surface,
            #[cfg(target_os = "emscripten")]
            Backing::PendingCanvas(_) => {
                unreachable!("a pending canvas's surface is made by `arrive` before any use")
            }
            Backing::Windowless => {
                unreachable!(
                    "a surface with no window has no WGPUSurface; its callers branch first"
                )
            }
            Backing::Offscreen(_) => {
                unreachable!("an offscreen surface has no WGPUSurface; its callers branch first")
            }
        }
    }

    // The surface's native formats in its preference order and the usages it supports, or why it has none: capabilities.formats is provider-allocated, and freeMembers runs on every path. A pending canvas asks with its null surface, which emdawnwebgpu never reads: it answers every canvas alike, from the browser's preferred canvas format (docs/wasm-toolchain.md checklist, emdawnwebgpu bumps).
    fn capabilities(
        &mut self,
        adapter: wg::WGPUAdapter,
        call: &str,
    ) -> Result<(Vec<wg::WGPUTextureFormat>, wg::WGPUTextureUsage), FfiError> {
        let surface = match &self.backing {
            Backing::Surface(surface) => *surface,
            #[cfg(target_os = "emscripten")]
            Backing::PendingCanvas(_) => ptr::null_mut(),
            Backing::Windowless => {
                return Ok(self
                    .offered
                    .clone()
                    .unwrap_or_else(|| (WINDOWLESS_FORMATS.to_vec(), WINDOWLESS_USAGES)));
            }
            Backing::Offscreen(_) => {
                let offered = (OFFSCREEN_FORMATS.to_vec(), OFFSCREEN_USAGES);
                self.offered = Some(offered.clone());
                return Ok(offered);
            }
        };
        unsafe {
            let mut capabilities = std::mem::zeroed::<wg::WGPUSurfaceCapabilities>();
            let status = wg::wgpuSurfaceGetCapabilities(surface, adapter, &mut capabilities);
            let formats = if status == wg::WGPUStatus_WGPUStatus_Success
                && !capabilities.formats.is_null()
            {
                std::slice::from_raw_parts(capabilities.formats, capabilities.formatCount).to_vec()
            } else {
                Vec::new()
            };
            // emdawnwebgpu leaves usages unset (zero): a canvas takes any usage a texture of its format could have, and the browser validates the configuration itself, which the call's deferred error report carries. All bits, so the pre-check below passes everything through to it.
            #[cfg(target_os = "emscripten")]
            let usages: wg::WGPUTextureUsage = !0;
            #[cfg(not(target_os = "emscripten"))]
            let usages = capabilities.usages;
            wg::wgpuSurfaceCapabilitiesFreeMembers(capabilities);
            if formats.is_empty() {
                return Err(FfiError::new(
                    FfiCode::External,
                    format!(
                        "{call}: the surface reports no capabilities (status {status}); the adapter may not be able to present to it"
                    ),
                ));
            }
            self.offered = Some((formats.clone(), usages));
            Ok((formats, usages))
        }
    }

    // Brings the frame record up to date before an acquire or a configure, and refuses while a frame is out. A frame destroyed unpresented is an error the RLL only recovers from, reported here (or by the Present that found it) and left Abandoned until the swapchain is recreated; a presented frame whose texture is still alive is a per-frame leak, reported once. Returns whether the surface has an abandoned frame to recover from.
    fn frame_settle(
        &mut self,
        surface: Rid<handle::Surface>,
        call: &str,
    ) -> Result<bool, FfiError> {
        match &self.frame {
            Frame::None => Ok(false),
            Frame::Abandoned => Ok(true),
            Frame::Out(token) if token.strong_count() > 0 => Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{call}: surface {:#x} has a frame out; Present it first",
                    surface.raw()
                ),
            )),
            Frame::Out(_) => {
                log::error!(
                    "{call}: surface {:#x}'s last frame was destroyed without Present; a frame must be presented once acquired (RenderFrame does this on every path). Recovering by recreating the swapchain",
                    surface.raw()
                );
                self.frame = Frame::Abandoned;
                Ok(true)
            }
            Frame::Presented(token) => {
                if token.strong_count() > 0 && !self.frame_leak_reported {
                    self.frame_leak_reported = true;
                    log::error!(
                        "{call}: surface {:#x}'s last frame texture is still alive after Present; destroy each frame's texture once presented, or every frame leaks one until demesne teardown (reported once per surface)",
                        surface.raw()
                    );
                }
                self.frame = Frame::None;
                Ok(false)
            }
        }
    }

    /// Acquires this frame's texture as a new TextureEntry, or None to skip the frame. One self-heal reconfigure on Outdated; a post-retry failure skips quietly, since the stored size may be stale until the resize event arrives.
    pub(crate) fn acquire(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
    ) -> Result<Option<TextureEntry>, FfiError> {
        const CALL: &str = "render_surface_get_current_texture";
        let gpu = ctx.live();
        let abandoned = self.frame_settle(surface, CALL)?;
        let (format, width, height) = match self.config {
            SurfaceConfig::NeverConfigured => {
                return Err(FfiError::new(
                    FfiCode::InvalidArgument,
                    format!("{CALL}: surface {:#x} was never configured", surface.raw()),
                ));
            }
            // Minimized is normal: no frame.
            SurfaceConfig::ZeroSized => return Ok(None),
            SurfaceConfig::Configured {
                format,
                width,
                height,
                ..
            } => (format, width, height),
        };
        let vocabulary_format = RenderTextureFormat::from_wgpu(format)
            .expect("Configure accepts only vocabulary formats");
        // The app is on its way to the background or back.
        if let Backing::Windowless = self.backing {
            return Ok(None);
        }
        if let Backing::Offscreen(image) = &mut self.backing {
            let texture = image
                .texture
                .as_ref()
                .expect("a configured offscreen surface has its texture")
                .0;
            image.presented = false;
            // The frame's TextureEntry releases its reference when destroyed; the image keeps its own.
            unsafe { wg::wgpuTextureAddRef(texture) };
            let token = Arc::new(());
            self.frame = Frame::Out(Arc::downgrade(&token));
            return Ok(Some(TextureEntry::new_frame(
                texture,
                width,
                height,
                vocabulary_format,
                token,
            )));
        }
        // A canvas still on its way skips the frame, the one a new window on a threaded web build costs.
        #[cfg(target_os = "emscripten")]
        if !self.arrive(surface, ctx, CALL)? {
            return Ok(None);
        }
        let raw = self.surface_raw();
        if abandoned {
            // A canvas hands out a fresh texture each turn whatever happened to the last, so only a native swapchain needs recreating.
            #[cfg(not(target_os = "emscripten"))]
            self.configure_backing(gpu.device);
            self.frame = Frame::None;
        }
        // The texture is ReturnedWithOwnership on every status, so each skip releases it.
        for attempt in 0..2 {
            let mut surface_texture = unsafe { std::mem::zeroed::<wg::WGPUSurfaceTexture>() };
            unsafe { wg::wgpuSurfaceGetCurrentTexture(raw, &mut surface_texture) };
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
                    self.lost_streak = 0;
                    let token = Arc::new(());
                    self.frame = Frame::Out(Arc::downgrade(&token));
                    return Ok(Some(TextureEntry::new_frame(
                        surface_texture.texture,
                        width,
                        height,
                        vocabulary_format,
                        token,
                    )));
                }
                wg::WGPUSurfaceGetCurrentTextureStatus_WGPUSurfaceGetCurrentTextureStatus_Outdated => {
                    release_texture();
                    if attempt == 0 {
                        self.configure_backing(gpu.device);
                        continue;
                    }
                    log::debug!("{CALL}: surface {:#x} still outdated after reconfigure; skipping the frame", surface.raw());
                    return Ok(None);
                }
                // webgpu.h's Lost wants the surface fully reinitialized, so reconfiguring is no remedy, and against a window that died it would only add a configure error. The usual cause is just that: a window destroyed outside the engine between the pump that would have reported it and this acquire, after which the window goes at the next pump, so the first is expected and quiet. A surface still lost at its next acquire is something else, reported once.
                wg::WGPUSurfaceGetCurrentTextureStatus_WGPUSurfaceGetCurrentTextureStatus_Lost => {
                    release_texture();
                    if lost_acquire_level(&mut self.lost_streak) == log::Level::Warn {
                        log::warn!("{CALL}: surface {:#x} is still lost; skipping its frames until an acquire succeeds", surface.raw());
                    } else {
                        log::debug!("{CALL}: surface {:#x} is lost; skipping the frame", surface.raw());
                    }
                    return Ok(None);
                }
                wg::WGPUSurfaceGetCurrentTextureStatus_WGPUSurfaceGetCurrentTextureStatus_Timeout => {
                    release_texture();
                    log::debug!("{CALL}: surface {:#x} acquire timed out; skipping the frame", surface.raw());
                    return Ok(None);
                }
                // vendor: wgpu-native reports occlusion (window minimized/covered) through an extension status value in the standard field; the surface stays valid and the frame just skips. The web provider has no such value (a hidden page just stops getting animation frames).
                #[cfg(not(target_os = "emscripten"))]
                buckminster_webgpu_sys::wgpu_native::WGPUNativeSurfaceGetCurrentTextureStatus_WGPUSurfaceGetCurrentTextureStatus_Occluded => {
                    release_texture();
                    log::debug!("{CALL}: surface {:#x} is occluded; skipping the frame", surface.raw());
                    return Ok(None);
                }
                _ => {
                    release_texture();
                    return Err(FfiError::new(
                        FfiCode::External,
                        format!("{CALL}: surface {:#x} acquire failed with status {status}", surface.raw()),
                    ));
                }
            }
        }
        unreachable!("the acquire loop returns on every path within two attempts");
    }
}

// Counts a lost acquire into `streak` (zeroed by a good one) and says how loudly to report it: only the second in a row warns, since the first is the expected destroy race and every one after is the same failure again.
fn lost_acquire_level(streak: &mut u32) -> log::Level {
    *streak = streak.saturating_add(1);
    if *streak == 2 {
        log::Level::Warn
    } else {
        log::Level::Debug
    }
}

// How long to wait for the GPU: well inside what a phone allows its app's callback, and far past any frame's work.
#[cfg(not(target_os = "emscripten"))]
const IDLE_TIMEOUT: std::time::Duration = std::time::Duration::from_secs(2);

// Returns once the GPU has finished everything submitted to `queue`, or has had long enough to (logged). Through ProcessEvents, as every completion comes, and never wgpuDevicePoll: wgpu-native ends the process when that fails, as it can for a lost device, while ProcessEvents passes over a device that fails.
#[cfg(not(target_os = "emscripten"))]
fn wait_idle(instance: wg::WGPUInstance, queue: wg::WGPUQueue, call: &str) {
    let done = Arc::new(AtomicBool::new(false));
    let callback_info = wg::WGPUQueueWorkDoneCallbackInfo {
        nextInChain: ptr::null_mut(),
        mode: wg::WGPUCallbackMode_WGPUCallbackMode_AllowProcessEvents,
        callback: Some(work_done),
        userdata1: Arc::into_raw(Arc::clone(&done)).cast_mut().cast::<c_void>(),
        userdata2: ptr::null_mut(),
    };
    let _future = unsafe { wg::wgpuQueueOnSubmittedWorkDone(queue, callback_info) };
    let started = std::time::Instant::now();
    loop {
        unsafe { wg::wgpuInstanceProcessEvents(instance) };
        if done.load(Ordering::Acquire) {
            return;
        }
        if started.elapsed() > IDLE_TIMEOUT {
            log::error!(
                "{call}: the GPU still had work after {IDLE_TIMEOUT:?}; going on without waiting for it"
            );
            return;
        }
        std::thread::sleep(std::time::Duration::from_micros(200));
    }
}

// Same exactly-once Arc accounting as the init completion callbacks (render.rs): a wait that gave up leaves the provider its count. Any status ends the wait, since work that failed is over too.
#[cfg(not(target_os = "emscripten"))]
unsafe extern "C" fn work_done(
    _status: wg::WGPUQueueWorkDoneStatus,
    _message: wg::WGPUStringView,
    userdata1: *mut c_void,
    _userdata2: *mut c_void,
) {
    let done = unsafe { Arc::from_raw(userdata1.cast::<AtomicBool>()) };
    done.store(true, Ordering::Release);
}

// A page can't wait for the GPU, nor does it need to: the browser owns what a canvas presents.
#[cfg(target_os = "emscripten")]
fn wait_idle(_instance: wg::WGPUInstance, _queue: wg::WGPUQueue, _call: &str) {}

/// Returns once the GPU has finished everything the calling thread's demesnes submitted, for a host whose platform forbids GPU work from the moment its app is in the background: called after the suspending frame, before the platform's callback returns. A demesne of another thread is that thread's to finish. Gives up on a demesne after two seconds, logged. Called Rust-to-Rust; does nothing on web.
pub fn render_wait_idle() {
    const CALL: &str = "render_wait_idle";
    for demesne in demesnes_owned_here() {
        // One that fails (poisoned by an earlier panic) mustn't cost the others their wait.
        let waited = with_demesne(demesne, |d| {
            if let Some((instance, queue)) = state_mut(d).and_then(|state| state.submitting()) {
                wait_idle(instance, queue, CALL);
            }
            Ok(())
        });
        if let Err(error) = waited {
            log::error!("{CALL}: demesne {:#x}: {}", demesne.raw(), error.message);
        }
    }
}

/// The surface's native window is about to go while its Window stays, as a phone app's does in the background: the surface waits for the GPU to finish with it, lets go of it and drops the source's window, all before this returns, so a host calls it inside the platform's own callback, which is the last moment the window is valid. Until `render_surface_window_return` gives it another, GetCurrentTexture skips its frames and a Configure is kept for later, so the game keeps its window, surface, device and resources. Returns false when the surface is gone, destroyed by the game, which a host can't have known.
///
/// Called Rust-to-Rust, on the demesne's thread and never from inside a frame. It takes the demesne's lock, so the host must hold none of its own that the RLL's calls into it could want.
pub fn render_surface_window_release(
    demesne: Rid<buckminster_core::handle::Demesne>,
    surface: Rid<handle::Surface>,
) -> Result<bool, FfiError> {
    with_surfaces(demesne, "render_surface_window_release", |surfaces, ctx| {
        let Ok(entry) = surfaces.try_get_mut(surface) else {
            return Ok(false);
        };
        entry.window_release(surface, ctx);
        Ok(true)
    })
    .map(|found| found.unwrap_or(false))
}

/// Gives a surface whose window was released its next one, configured as it was last asked to be; the window may be another size, which the resize the host then reports brings the game to configure for. Returns false when the surface is gone, destroyed by the game meanwhile. Fails, leaving the surface without a window, when nothing can be presented to the new one as configured. Called as `render_surface_window_release` is.
pub fn render_surface_window_return(
    demesne: Rid<buckminster_core::handle::Demesne>,
    surface: Rid<handle::Surface>,
    source: SurfaceSource,
) -> Result<bool, FfiError> {
    with_surfaces(demesne, "render_surface_window_return", |surfaces, ctx| {
        let Ok(entry) = surfaces.try_get_mut(surface) else {
            return Ok(false);
        };
        entry.window_return(surface, ctx, source).map(|()| true)
    })
    .map(|found| found.unwrap_or(false))
}

// The demesne's surfaces, in the call scope the generated wrappers use; None when render init was never started, so there are none.
fn with_surfaces<R>(
    demesne: Rid<buckminster_core::handle::Demesne>,
    call: &'static str,
    body: impl FnOnce(
        &mut RidAllocator<handle::Surface, SurfaceEntry>,
        DeviceCtx,
    ) -> Result<R, FfiError>,
) -> Result<Option<R>, FfiError> {
    with_demesne(demesne, |d| {
        DeviceScope::run(demesne, d, call, |d| match surface_children(demesne, d) {
            Some((surfaces, ctx)) => body(surfaces, ctx).map(Some),
            None => Ok(None),
        })
    })
}

/// A window-backed render target. Created through a per-host seam (RenderContext.CreateSurface); everything after creation is host-agnostic. Configure it, then each frame take GetCurrentTexture, render into it, Present, and Destroy the frame texture (RenderFrame does the frame's part). Configure again on the window's resize events: the RLL owns the surface, the window module just reports. A surface left undestroyed is released at demesne teardown with a leak report, so destroy explicitly.
#[buckminster_object(prefix = render_surface, marker = crate::handle::Surface, access = crate::render::surface_children, scope = crate::render::DeviceScope, cs_class)]
impl SurfaceEntry {
    /// Creates a WGPUSurface on the demesne's instance for the source's window. Called Rust-to-Rust by the platform host, never over the FFI. Returns the null handle, with the reason logged, when the demesne has no ready render device: a window whose platform can't present is a domain outcome, not misuse. The window drops when the surface is released, or immediately on failure.
    #[object(create(rust_only))]
    pub fn create(ctx: DeviceCtx, source: SurfaceSource) -> Option<SurfaceEntry> {
        if ctx.ready("render_surface_create").is_err() {
            log::error!(
                "render_surface_create: demesne {:#x} has no ready render device; returning the null handle",
                ctx.demesne.raw()
            );
            return None;
        }
        SurfaceEntry::from_source(ctx, source, "render_surface_create")
    }

    /// The format to configure this surface with: always an sRGB-encoding one, so shaders write linear color and the GPU encodes it for the display. The first such format the surface prefers, offered through a view format where the surface itself lists only the unorm one. Fails when the surface can present no sRGB-encoding format (one offering only float formats).
    #[object(getter)]
    fn preferred_format(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
    ) -> Result<RenderTextureFormat, FfiError> {
        const CALL: &str = "render_surface_preferred_format";
        let (native, _) = self.capabilities(ctx.live().adapter, CALL)?;
        format_preferred(&formats_offered(&native)).ok_or_else(|| {
            FfiError::new(
                FfiCode::External,
                format!("{CALL}: surface {:#x} can present no sRGB-encoding format the RLL supports (it offers {native:?}), so it has no way to show linear color", surface.raw()),
            )
        })
    }

    /// Configures (or reconfigures, on resize) the surface. A zero size parks it (minimized): GetCurrentTexture returns null until a nonzero configure. Fails for a format or usage the surface doesn't support, or while a frame is out.
    fn configure(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
        configuration: RenderSurfaceConfiguration<'_>,
    ) -> Result<(), FfiError> {
        const CALL: &str = "render_surface_configure";
        let gpu = ctx.live();
        // Recreating or dropping the swapchain below recovers an abandoned frame, so the record clears only once one of them ran: a configure refused first still owes the recovery.
        self.frame_settle(surface, CALL)?;
        if configuration.width == 0 || configuration.height == 0 {
            // A pending canvas has nothing configured yet; its arrival applies the stored configuration.
            match &mut self.backing {
                Backing::Surface(raw) => unsafe { wg::wgpuSurfaceUnconfigure(*raw) },
                #[cfg(target_os = "emscripten")]
                Backing::PendingCanvas(_) => {}
                Backing::Windowless => {}
                Backing::Offscreen(image) => *image = OffscreenImage::empty(),
            }
            self.config = SurfaceConfig::ZeroSized;
            self.frame = Frame::None;
            return Ok(());
        }
        // Checked here rather than left to the provider: a configure it rejected would leave this entry describing a configuration the surface doesn't have.
        let format = configuration.format.to_wgpu();
        let (native, usages) = self.capabilities(gpu.adapter, CALL)?;
        let Some((base, _)) = format_configured(&native, format) else {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{CALL}: surface {:#x} cannot present {:?} (it offers {:?}); configure it with its PreferredFormat",
                    surface.raw(),
                    configuration.format,
                    formats_offered(&native)
                ),
            ));
        };
        let usage = texture_usage_to_wgpu(configuration.usage);
        if usage & !usages != 0 {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{CALL}: surface {:#x} doesn't support usage bits {:#x} (it supports {usages:#x})",
                    surface.raw(),
                    usage & !usages
                ),
            ));
        }
        self.config = SurfaceConfig::Configured {
            format,
            base,
            usage,
            width: configuration.width,
            height: configuration.height,
        };
        self.configure_backing(gpu.device);
        self.frame = Frame::None;
        Ok(())
    }

    /// Presents the frame GetCurrentTexture handed out, once the work rendering it is submitted. Destroy the frame texture afterwards; it can't be rendered to again, and one left alive is reported at the next acquire. Fails when no frame is out, or when its texture was destroyed first. On web the browser shows the frame when the animation-frame callback that rendered it returns, so render and Present within one frame of the host's loop. A surface's first successful Present logs an Info record saying so.
    #[expect(unused_variables)]
    fn present(&mut self, surface: Rid<handle::Surface>, ctx: DeviceCtx) -> Result<(), FfiError> {
        self.present_frame(surface, "render_surface_present", false)
    }

    /// Presents as Present does a frame shown while the game loads, which counts as no frame of the game's: neither as its first, nor for HasPresented.
    #[object(internal)]
    #[expect(unused_variables)]
    fn present_loading(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
    ) -> Result<(), FfiError> {
        self.present_frame(surface, "render_surface_present_loading", true)
    }

    /// Whether an offscreen surface holds a presented frame, of the game's own or, for `loading`, one shown while it loaded: one presented since its last Configure, with no acquire since. For test support, which waits on it. Fails for a window's surface.
    #[object(internal)]
    #[expect(unused_variables)]
    fn has_presented(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
        loading: bool,
    ) -> Result<bool, FfiError> {
        let image = self.offscreen(surface, "render_surface_has_presented")?;
        Ok(image.presented && image.presented_loading == loading)
    }

    /// Starts reading back an offscreen surface's last presented frame, as RGBA8 in the format it was configured with: copies it into a mappable buffer and requests the map. RenderPump completes it; poll CaptureStatus, then CaptureTake with a buffer of CaptureWidth x CaptureHeight x 4 bytes. A Configure ends a capture in flight. For test support, never sim input. Fails for a window's surface, one with no presented frame, or one with a capture in flight.
    #[object(internal)]
    fn capture_start(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
    ) -> Result<(), FfiError> {
        const CALL: &str = "render_surface_capture_start";
        let gpu = ctx.live();
        let config = self.config;
        let image = self.offscreen(surface, CALL)?;
        let (
            SurfaceConfig::Configured {
                base,
                width,
                height,
                ..
            },
            Some(texture),
            true,
        ) = (config, &image.texture, image.presented)
        else {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{CALL}: surface {:#x} has no presented frame to capture (none presented since its last Configure, or one acquired since)",
                    surface.raw()
                ),
            ));
        };
        let format = RenderTextureFormat::from_wgpu(base)
            .expect("an offscreen surface is configured only with RGBA8 formats");
        let texture = texture.0;
        image
            .capture
            .start(CALL, gpu.device, gpu.queue, texture, width, height, format)
    }

    /// Where the surface's capture stands. Fails when none was started, or a Configure ended it.
    #[object(internal)]
    #[expect(unused_variables)]
    fn capture_status(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
    ) -> Result<RenderReadbackStatus, FfiError> {
        const CALL: &str = "render_surface_capture_status";
        self.offscreen(surface, CALL)?.capture.status(CALL)
    }

    /// The width in pixels of the frame CaptureTake hands back: the surface's configured width when the capture started.
    #[object(internal)]
    #[expect(unused_variables)]
    fn capture_width(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
    ) -> Result<u32, FfiError> {
        const CALL: &str = "render_surface_capture_width";
        Ok(self.offscreen(surface, CALL)?.capture.size(CALL)?.0)
    }

    /// The height in pixels of the frame CaptureTake hands back: the surface's configured height when the capture started.
    #[object(internal)]
    #[expect(unused_variables)]
    fn capture_height(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
    ) -> Result<u32, FfiError> {
        const CALL: &str = "render_surface_capture_height";
        Ok(self.offscreen(surface, CALL)?.capture.size(CALL)?.1)
    }

    /// Takes a Ready capture's pixels, tightly packed RGBA8 rows from the top, and ends the capture. Fails unless it is Ready; a Failed one is ended too, with the provider's reason.
    #[object(internal)]
    #[expect(unused_variables)]
    fn capture_take(
        &mut self,
        surface: Rid<handle::Surface>,
        ctx: DeviceCtx,
        pixels: &mut [u8],
    ) -> Result<(), FfiError> {
        const CALL: &str = "render_surface_capture_take";
        self.offscreen(surface, CALL)?.capture.take(CALL, pixels)
    }

    /// Destroys a surface, releasing its GPU object and its hold on the host's window immediately rather than at demesne teardown.
    #[object(destroy)]
    fn destroy(self) {
        // The one call after an abandon that no later acquire or configure would report.
        if let Frame::Out(token) = &self.frame
            && token.strong_count() == 0
        {
            log::error!(
                "render_surface_destroy: the surface's last frame was destroyed without Present; a frame must be presented once acquired (RenderFrame does this on every path)"
            );
        }
    }
}

/// Creates an offscreen surface on the demesne (SurfaceSource::offscreen): no window, frames render into a texture of its own, and test support captures the last presented one. For test platforms, which have no display; returns the null handle, with the reason logged, when the demesne has no ready render device.
#[buckminster_export(ret_names(surface))]
pub(crate) fn render_surface_create_offscreen(
    demesne: Rid<buckminster_core::handle::Demesne>,
) -> Result<Rid<handle::Surface>, FfiError> {
    render_surface_create(demesne, SurfaceSource::offscreen())
}

/// Creates a surface whose window is gone for the moment (`SurfaceSource::windowless`), for test support; returns the null handle, with the reason logged, when the demesne has no ready render device.
#[buckminster_export(ret_names(surface))]
pub(crate) fn render_surface_create_windowless(
    demesne: Rid<buckminster_core::handle::Demesne>,
) -> Result<Rid<handle::Surface>, FfiError> {
    render_surface_create(demesne, SurfaceSource::windowless())
}

/// Takes an offscreen surface's window away as a phone's system does (`render_surface_window_release`), for test support: false when the game has destroyed the surface.
#[buckminster_export(ret_names(found))]
pub(crate) fn render_surface_offscreen_window_release(
    demesne: Rid<buckminster_core::handle::Demesne>,
    surface: Rid<handle::Surface>,
) -> Result<bool, FfiError> {
    render_surface_window_release(demesne, surface)
}

/// Gives an offscreen surface a window again (`render_surface_window_return`), for test support: false when the game has destroyed the surface.
#[buckminster_export(ret_names(found))]
pub(crate) fn render_surface_offscreen_window_return(
    demesne: Rid<buckminster_core::handle::Demesne>,
    surface: Rid<handle::Surface>,
) -> Result<bool, FfiError> {
    render_surface_window_return(demesne, surface, SurfaceSource::offscreen())
}

// The ready-demesne tests need a WebGPU adapter (test, test-all and coverage offer them the software Vulkan driver provisioning resolves, for machines with no GPU, tools/lib/softvulkan.py). Real surfaces need a live window, so this covers only the headless-reachable paths.
#[cfg(test)]
#[cfg(not(target_os = "emscripten"))]
mod tests {
    use std::num::NonZeroIsize;
    use std::ptr::NonNull;
    use std::sync::mpsc;

    use buckminster_core::demesne::{demesne_create, demesne_destroy};
    use buckminster_core::ffi::{FfiCode, FfiError};
    use buckminster_core::handle as core_handle;
    use raw_window_handle::{
        DisplayHandle, HandleError, RawDisplayHandle, RawWindowHandle, WaylandDisplayHandle,
        WaylandWindowHandle, Win32WindowHandle, WindowHandle, WindowsDisplayHandle,
        XcbDisplayHandle, XcbWindowHandle, XlibDisplayHandle, XlibWindowHandle,
    };

    use crate::render::{RenderInitStatus, render_init_start, render_pump};

    use super::*;

    const RGBA8: wg::WGPUTextureFormat = wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8Unorm;
    const RGBA8_SRGB: wg::WGPUTextureFormat =
        wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8UnormSrgb;
    const BGRA8: wg::WGPUTextureFormat = wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8Unorm;
    const BGRA8_SRGB: wg::WGPUTextureFormat =
        wg::WGPUTextureFormat_WGPUTextureFormat_BGRA8UnormSrgb;
    const RGBA16F: wg::WGPUTextureFormat = wg::WGPUTextureFormat_WGPUTextureFormat_RGBA16Float;

    #[buckminster_test_support::test]
    fn offered_formats_add_each_unorm_formats_missing_srgb_sibling_ahead_of_it() {
        // A canvas: unorm only.
        assert_eq!(
            formats_offered(&[BGRA8, RGBA8, RGBA16F]),
            [BGRA8_SRGB, BGRA8, RGBA8_SRGB, RGBA8, RGBA16F]
        );
        // A desktop surface listing both keeps its own order and gains no duplicate.
        assert_eq!(
            formats_offered(&[BGRA8_SRGB, BGRA8, RGBA16F]),
            [BGRA8_SRGB, BGRA8, RGBA16F]
        );
    }

    #[buckminster_test_support::test]
    fn preferred_format_is_the_first_srgb_encoding_one_even_behind_a_float_or_unorm_one() {
        assert_eq!(
            format_preferred(&formats_offered(&[RGBA16F, BGRA8])),
            Some(RenderTextureFormat::Bgra8UnormSrgb)
        );
        // A unorm format's sibling takes its place in the surface's order.
        assert_eq!(
            format_preferred(&formats_offered(&[BGRA8, RGBA8_SRGB])),
            Some(RenderTextureFormat::Bgra8UnormSrgb)
        );
        assert_eq!(
            format_preferred(&formats_offered(&[RGBA16F, RGBA8_SRGB, BGRA8])),
            Some(RenderTextureFormat::Rgba8UnormSrgb)
        );
    }

    #[buckminster_test_support::test]
    fn preferred_format_refuses_a_surface_with_no_srgb_encoding_format() {
        assert_eq!(format_preferred(&formats_offered(&[RGBA16F])), None);
    }

    #[buckminster_test_support::test]
    fn a_sibling_the_surface_lacks_configures_its_base_with_a_view_format() {
        assert_eq!(
            format_configured(&[BGRA8], BGRA8_SRGB),
            Some((BGRA8, Some(BGRA8_SRGB)))
        );
        assert_eq!(
            format_configured(&[BGRA8_SRGB, BGRA8], BGRA8_SRGB),
            Some((BGRA8_SRGB, None))
        );
        assert_eq!(format_configured(&[BGRA8], BGRA8), Some((BGRA8, None)));
        assert_eq!(format_configured(&[BGRA8], RGBA8_SRGB), None);
        assert_eq!(
            format_configured(&[RGBA16F], RGBA16F),
            Some((RGBA16F, None))
        );
    }

    fn configuration(width: u32, height: u32) -> RenderSurfaceConfiguration<'static> {
        RenderSurfaceConfiguration {
            format: RenderTextureFormat::Bgra8Unorm,
            usage: buckminster_core::ffi::Flags::from(
                crate::vocab::RenderTextureUsage::RenderAttachment,
            ),
            width,
            height,
            lifetime: std::marker::PhantomData,
        }
    }

    fn ok<T>(result: Result<T, FfiError>, what: &str) -> T {
        match result {
            Ok(value) => value,
            Err(error) => panic!("{what}: {}", error.message),
        }
    }

    fn ready_demesne() -> Rid<core_handle::Demesne> {
        let demesne = ok(demesne_create(), "demesne create failed");
        ok(render_init_start(demesne), "init start failed");
        // Time-bounded, not pump-bounded: init's clear probe waits on the GPU, which a fast pump loop can outrun.
        let started = std::time::Instant::now();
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
            assert!(
                started.elapsed() < std::time::Duration::from_secs(30),
                "render init never became ready"
            );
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
        let boxed = ptr::from_ref(
            &**source
                .window
                .as_ref()
                .expect("a window source owns its window"),
        )
        .cast::<c_void>()
        .cast_mut();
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
    fn configure_and_present_before_init_are_loud() {
        let demesne = ok(demesne_create(), "demesne create failed");
        let error = render_surface_configure(demesne, Rid::NULL, configuration(64, 64))
            .expect_err("configure without render state must be a lifecycle error");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error = render_surface_present(demesne, Rid::NULL)
            .expect_err("present without render state must be a lifecycle error");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    fn bare_entry(frame: Frame) -> SurfaceEntry {
        let mut entry = SurfaceEntry::new(Backing::Surface(ptr::null_mut()), None);
        entry.frame = frame;
        entry
    }

    #[buckminster_test_support::test]
    fn an_offscreen_surface_offers_rgba8_srgb_first_without_asking_any_provider() {
        let mut entry = bare_entry(Frame::None);
        entry.backing = Backing::Offscreen(OffscreenImage::empty());
        // A null adapter: the provider is never asked, since there is no WGPUSurface to ask about.
        let (native, usages) = entry
            .capabilities(ptr::null_mut(), "probe")
            .expect("an offscreen surface's capabilities are fixed");
        assert_eq!(
            format_preferred(&formats_offered(&native)),
            Some(RenderTextureFormat::Rgba8UnormSrgb)
        );
        assert_eq!(
            format_configured(&native, RGBA8_SRGB),
            Some((RGBA8_SRGB, None))
        );
        assert_ne!(usages & wg::WGPUTextureUsage_RenderAttachment, 0);
    }

    #[buckminster_test_support::test]
    fn a_lost_surface_warns_once_on_its_second_acquire_in_a_row() {
        let mut streak = 0;
        let levels: Vec<log::Level> = (0..4).map(|_| lost_acquire_level(&mut streak)).collect();
        assert_eq!(
            levels,
            [
                log::Level::Debug,
                log::Level::Warn,
                log::Level::Debug,
                log::Level::Debug
            ]
        );
        // A good acquire zeroes the streak, so a later loss starts over.
        streak = 0;
        assert_eq!(lost_acquire_level(&mut streak), log::Level::Debug);
        assert_eq!(lost_acquire_level(&mut streak), log::Level::Warn);
    }

    #[buckminster_test_support::test]
    fn a_frame_out_refuses_acquire_and_configure_until_presented() {
        let token = Arc::new(());
        let mut entry = bare_entry(Frame::Out(Arc::downgrade(&token)));
        let error = entry
            .frame_settle(Rid::NULL, "probe")
            .expect_err("a live frame is out");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        assert!(matches!(entry.frame, Frame::Out(_)));
    }

    #[buckminster_test_support::test]
    fn a_frame_destroyed_unpresented_is_abandoned_until_the_swapchain_is_recreated() {
        let token = Arc::new(());
        let mut entry = bare_entry(Frame::Out(Arc::downgrade(&token)));
        drop(token);
        log.expect(log::Level::Error, |record| {
            record.message.contains("destroyed without Present")
        });
        assert!(ok(entry.frame_settle(Rid::NULL, "probe"), "settle failed"));
        assert!(matches!(entry.frame, Frame::Abandoned));
        // Still owed a recovery: settling again (a zero-size park, say) doesn't forget it.
        assert!(ok(entry.frame_settle(Rid::NULL, "probe"), "settle failed"));
    }

    #[buckminster_test_support::test]
    fn a_presented_frame_still_alive_is_reported_once_and_a_destroyed_one_not_at_all() {
        let token = Arc::new(());
        let mut entry = bare_entry(Frame::Presented(Arc::downgrade(&token)));
        log.expect(log::Level::Error, |record| {
            record.message.contains("still alive after Present")
        });
        assert!(!ok(entry.frame_settle(Rid::NULL, "probe"), "settle failed"));
        assert!(entry.frame_leak_reported);
        assert!(matches!(entry.frame, Frame::None));

        let destroyed = Arc::new(());
        let mut clean = bare_entry(Frame::Presented(Arc::downgrade(&destroyed)));
        drop(destroyed);
        assert!(!ok(clean.frame_settle(Rid::NULL, "probe"), "settle failed"));
        assert!(!clean.frame_leak_reported);
    }

    #[buckminster_test_support::test]
    fn present_after_the_frame_was_destroyed_fails_and_the_next_acquire_recovers_quietly() {
        let demesne = ready_demesne();
        let surface = insert_dummy_entry(demesne, fake_xlib_window(None));
        let token = Arc::new(());
        let weak = Arc::downgrade(&token);
        drop(token);
        ok(
            with_demesne(demesne, |d| {
                let (registry, _ctx) = crate::render::surface_children(demesne, d)
                    .expect("a ready demesne has render state");
                registry
                    .try_get_mut(surface)
                    .expect("the dummy entry is live")
                    .frame = Frame::Out(weak);
                Ok(())
            }),
            "frame setup failed",
        );
        let error = render_surface_present(demesne, surface).expect_err("the frame is gone");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(
            with_demesne(demesne, |d| {
                let (registry, _ctx) = crate::render::surface_children(demesne, d)
                    .expect("a ready demesne has render state");
                assert!(matches!(
                    registry
                        .try_get_mut(surface)
                        .expect("the dummy entry is live")
                        .frame,
                    Frame::Abandoned
                ));
                Ok(())
            }),
            "frame check failed",
        );
        remove_dummy_entry(demesne, surface);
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
                Ok(registry.insert(SurfaceEntry::new(
                    Backing::Surface(ptr::null_mut()),
                    Some(Box::new(window)),
                )))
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
        let error = render_surface_configure(demesne, surface, configuration(4, 4))
            .expect_err("a removed handle must be stale");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error =
            render_surface_present(demesne, surface).expect_err("a removed handle must be stale");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error =
            render_surface_destroy(demesne, surface).expect_err("a removed handle must be stale");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    #[cfg(any(target_os = "macos", target_os = "ios"))]
    #[buckminster_test_support::test]
    fn a_metal_layer_is_told_the_color_space_of_each_configurations_format() {
        use objc2_core_graphics::{
            CGColorSpace, kCGColorSpaceExtendedLinearSRGB, kCGColorSpaceSRGB,
        };
        use objc2_quartz_core::CAMetalLayer;

        let demesne = ready_demesne();
        let source = |metal: &CAMetalLayer| SurfaceSource {
            // SAFETY: the pointer is a live CAMetalLayer, which the wrapper retains.
            kind: SurfaceSourceKind::MetalLayer {
                layer: unsafe {
                    raw_window_metal::Layer::from_ca_layer(std::ptr::NonNull::from(metal).cast())
                },
            },
            window: None,
        };
        let configure = |surface, format| {
            ok(
                render_surface_configure(
                    demesne,
                    surface,
                    RenderSurfaceConfiguration {
                        format,
                        ..configuration(4, 4)
                    },
                ),
                "configure failed",
            );
        };
        let assert_space = |metal: &CAMetalLayer, linear: bool| {
            let space = metal.colorspace();
            let name = CGColorSpace::name(space.as_deref());
            // SAFETY: constants of the system's.
            let expected = unsafe {
                if linear {
                    kCGColorSpaceExtendedLinearSRGB
                } else {
                    kCGColorSpaceSRGB
                }
            };
            assert_eq!(name.as_deref(), Some(expected));
        };

        let first = CAMetalLayer::new();
        let surface = ok(
            render_surface_create(demesne, source(&first)),
            "surface create failed",
        );
        configure(surface, RenderTextureFormat::Bgra8UnormSrgb);
        assert_space(&first, false);
        configure(surface, RenderTextureFormat::Rgba16Float);
        assert_space(&first, true);

        // The next window's layer is told as it takes the configuration over.
        assert!(ok(
            render_surface_window_release(demesne, surface),
            "window release failed"
        ));
        let second = CAMetalLayer::new();
        assert!(ok(
            render_surface_window_return(demesne, surface, source(&second)),
            "window return failed"
        ));
        assert_space(&second, true);
        ok(
            render_surface_destroy(demesne, surface),
            "surface destroy failed",
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // The other demesne's registry rejects the handle by allocator id before any entry is touched.
    #[buckminster_test_support::test]
    fn foreign_handles_are_rejected_before_any_use() {
        let owner = ready_demesne();
        let other = ready_demesne();
        let surface = insert_dummy_entry(owner, fake_xlib_window(None));
        let error = render_surface_configure(other, surface, configuration(4, 4))
            .expect_err("a foreign handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error =
            render_surface_present(other, surface).expect_err("a foreign handle must be rejected");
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
        let error = render_surface_configure(demesne, Rid::NULL, configuration(64, 64))
            .expect_err("the null handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error = render_surface_present(demesne, Rid::NULL)
            .expect_err("the null handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let error = render_surface_destroy(demesne, Rid::NULL)
            .expect_err("the null handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    #[buckminster_test_support::test]
    fn demesne_teardown_drops_a_live_surface_entry_and_its_window() {
        log.expect(log::Level::Warn, |record| {
            record.message.contains("1 rll::surfaces")
        });
        let demesne = ready_demesne();
        let (sender, receiver) = mpsc::channel();
        let _surface = insert_dummy_entry(demesne, fake_xlib_window(Some(DropProbe(sender))));
        ok(demesne_destroy(demesne), "demesne destroy failed");
        receiver
            .try_recv()
            .expect("the surface entry's window must drop at demesne teardown");
    }
}
