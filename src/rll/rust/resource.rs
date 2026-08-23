//! RLL resources v0: render-target textures, command encoders carrying a clear pass, submission, and native-only blocking readback -- exactly the surface the M6 golden tests consume, nothing speculative. The texture format is hardcoded RGBA8Unorm: a one-variant format enum would be speculative API, and item 4 adds parameters where a real consumer can shape them.
//!
//! Storage is nested-in-parent: each demesne's RenderState owns one RidAllocator per child type (render.rs), so a child is reachable only through its own demesne -- a foreign demesne's handle fails the allocator-id check -- and its entry drops with the demesne (the Drop impls release the GPU objects; an undestroyed child at teardown is still released, plus reported by the allocator's leak report). Every export body runs under the demesne's mutex (with_demesne), which serializes all access to that demesne's children. The thin wrappers here are hand-written in exactly the shape #[buckminster_object] will generate -- access check, child accessor, handle resolution, dispatch -- and the entry methods are the bodies it will wrap.
//!
//! Error split, per the errors-are-bugs convention: domain failures (no ready device, zero-size texture) log a descriptive record and return the null RID or no-op; lifecycle-level caller bugs (a never-initialized demesne, stale or foreign handles, a wrong-size readback buffer) are InvalidArgument. A null RID fed back into any export here takes the lifecycle branch -- the original failure was already delivered at its causal site, and the cascade failing hard one call later is the intended shape. Caveat the convention inherits from the log pipeline: records are delivered only once logging is configured (buckminster_globals_init) -- an engine-less consumer of this raw surface gets the fail-soft behavior with the diagnostics dropped.

use std::ffi::c_void;
use std::panic::catch_unwind;
use std::ptr;
use std::sync::{Arc, Mutex};

use buckminster_core::demesne::{object_access_check, with_demesne};
use buckminster_core::ffi::{FfiCode, FfiError, buckminster_export};
use buckminster_core::handle as core_handle;
use buckminster_core::rid::Rid;
use buckminster_webgpu_sys::webgpu as wg;

use crate::handle;
use crate::render::{EncoderCtx, TextureCtx};

// Rule for every entry type here and in surface.rs: a method body never releases a handle its entry's Drop owns. Drop is the single release site, so consume bodies release only what they themselves create (submit: the command buffer), and destroy bodies are empty.
pub(crate) struct TextureEntry {
    texture: wg::WGPUTexture,
    view: wg::WGPUTextureView,
    width: u32,
    height: u32,
    #[cfg(test)]
    pub(crate) drop_probe: Option<std::sync::mpsc::Sender<()>>,
}
// Raw wgpu handles; internally synchronized by the provider (same justification as RenderCore).
unsafe impl Send for TextureEntry {}

// Null-guarded releases: test dummies carry null wgpu handles, and the release fns are not documented null-tolerant.
impl Drop for TextureEntry {
    fn drop(&mut self) {
        unsafe {
            if !self.view.is_null() {
                wg::wgpuTextureViewRelease(self.view);
            }
            if !self.texture.is_null() {
                wg::wgpuTextureRelease(self.texture);
            }
        }
        #[cfg(test)]
        if let Some(probe) = &self.drop_probe {
            probe.send(()).expect("texture drop probe has no receiver");
        }
    }
}

pub(crate) struct EncoderEntry {
    encoder: wg::WGPUCommandEncoder,
}
unsafe impl Send for EncoderEntry {}

impl Drop for EncoderEntry {
    fn drop(&mut self) {
        if !self.encoder.is_null() {
            unsafe { wg::wgpuCommandEncoderRelease(self.encoder) };
        }
    }
}

fn null_string_view() -> wg::WGPUStringView {
    wg::WGPUStringView {
        data: ptr::null(),
        length: wg::WGPU_STRLEN as usize,
    }
}

impl TextureEntry {
    /// Creates a render-target texture (RGBA8Unorm, renderable and copy-readable), owned by the demesne and released with it unless destroyed earlier. Returns the null handle -- with the reason logged -- when the demesne has no ready render device.
    fn create(ctx: TextureCtx, width: u32, height: u32) -> Option<TextureEntry> {
        let Some((_adapter, device, _queue)) = ctx.ready else {
            log::error!(
                "render_texture_create: demesne {:#x} has no ready render device; returning the null handle",
                ctx.demesne.raw()
            );
            return None;
        };
        if width == 0 || height == 0 {
            log::error!(
                "render_texture_create: zero-sized texture ({width}x{height}) requested on demesne {:#x}; returning the null handle",
                ctx.demesne.raw()
            );
            return None;
        }
        let descriptor = wg::WGPUTextureDescriptor {
            nextInChain: ptr::null_mut(),
            label: null_string_view(),
            usage: wg::WGPUTextureUsage_RenderAttachment | wg::WGPUTextureUsage_CopySrc,
            dimension: wg::WGPUTextureDimension_WGPUTextureDimension_2D,
            size: wg::WGPUExtent3D {
                width,
                height,
                depthOrArrayLayers: 1,
            },
            format: wg::WGPUTextureFormat_WGPUTextureFormat_RGBA8Unorm,
            mipLevelCount: 1,
            sampleCount: 1,
            viewFormatCount: 0,
            viewFormats: ptr::null(),
        };
        // Validation failures surface through the uncaptured-error callback into the log -- fail-soft by construction; the returned object is the provider's error texture and later ops on it log the same way.
        let texture = unsafe { wg::wgpuDeviceCreateTexture(device, &descriptor) };
        let view = unsafe { wg::wgpuTextureCreateView(texture, ptr::null()) };
        Some(TextureEntry {
            texture,
            view,
            width,
            height,
            #[cfg(test)]
            drop_probe: None,
        })
    }

    /// Reads a texture back as tightly-packed RGBA8 bytes, blocking until the GPU completes. Native-only: the browser cannot block on a buffer map, so this exists for tests and tooling (readback never feeds sim -- the Determinism rules).
    fn read_rgba8(
        &mut self,
        _texture: Rid<handle::Texture>,
        ctx: TextureCtx,
        pixels: &mut [u8],
    ) -> Result<(), FfiError> {
        let Some((_adapter, device, queue)) = ctx.ready else {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_texture_read_rgba8: demesne {:#x} has no ready render device",
                    ctx.demesne.raw()
                ),
            ));
        };
        let instance = ctx.instance;
        let (raw_texture, width, height) = (self.texture, self.width, self.height);
        let expected = width as usize * height as usize * 4;
        if pixels.len() != expected {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_texture_read_rgba8: buffer holds {} bytes but the {width}x{height} texture needs exactly {expected}",
                    pixels.len()
                ),
            ));
        }

        // Copy the texture into a mappable staging buffer; WebGPU requires bytesPerRow be a 256 multiple, so rows are strided in the staging buffer and repacked tightly below.
        let bytes_per_row = (width * 4).div_ceil(256) * 256;
        let buffer_size = bytes_per_row as u64 * height as u64;
        let buffer_descriptor = wg::WGPUBufferDescriptor {
            nextInChain: ptr::null_mut(),
            label: null_string_view(),
            usage: wg::WGPUBufferUsage_CopyDst | wg::WGPUBufferUsage_MapRead,
            size: buffer_size,
            mappedAtCreation: 0,
        };
        let buffer = unsafe { wg::wgpuDeviceCreateBuffer(device, &buffer_descriptor) };
        let source = wg::WGPUTexelCopyTextureInfo {
            texture: raw_texture,
            mipLevel: 0,
            origin: wg::WGPUOrigin3D { x: 0, y: 0, z: 0 },
            aspect: wg::WGPUTextureAspect_WGPUTextureAspect_All,
        };
        let destination = wg::WGPUTexelCopyBufferInfo {
            layout: wg::WGPUTexelCopyBufferLayout {
                offset: 0,
                bytesPerRow: bytes_per_row,
                rowsPerImage: height,
            },
            buffer,
        };
        let extent = wg::WGPUExtent3D {
            width,
            height,
            depthOrArrayLayers: 1,
        };
        unsafe {
            let encoder = wg::wgpuDeviceCreateCommandEncoder(device, ptr::null());
            wg::wgpuCommandEncoderCopyTextureToBuffer(encoder, &source, &destination, &extent);
            let commands = wg::wgpuCommandEncoderFinish(encoder, ptr::null());
            wg::wgpuQueueSubmit(queue, 1, &commands);
            wg::wgpuCommandBufferRelease(commands);
            wg::wgpuCommandEncoderRelease(encoder);
        }

        let slot: Arc<Mutex<MapDone>> = Arc::new(Mutex::new(MapDone::default()));
        let callback_info = wg::WGPUBufferMapCallbackInfo {
            nextInChain: ptr::null_mut(),
            mode: wg::WGPUCallbackMode_WGPUCallbackMode_AllowProcessEvents,
            callback: Some(buffer_map_done),
            userdata1: Arc::into_raw(Arc::clone(&slot)).cast_mut().cast::<c_void>(),
            userdata2: ptr::null_mut(),
        };
        let _future = unsafe {
            wg::wgpuBufferMapAsync(
                buffer,
                wg::WGPUMapMode_Read,
                0,
                buffer_size as usize,
                callback_info,
            )
        };
        // Bounded wait: DevicePoll(wait) blocks until queue progress, ProcessEvents delivers the map callback; the bound turns a never-delivered completion into a loud error instead of a spin.
        let mut waits = 0;
        let (status, message) = loop {
            // vendor: wgpuDevicePoll is wgpu-native-only; blocking readback is the sanctioned native-only feature, and the browser path never reaches this export.
            unsafe { buckminster_webgpu_sys::wgpu_native::wgpuDevicePoll(device, 1, ptr::null()) };
            unsafe { wg::wgpuInstanceProcessEvents(instance) };
            if let Some(result) = slot
                .lock()
                .expect("readback map slot poisoned: a panic escaped the map callback")
                .result
                .take()
            {
                break result;
            }
            waits += 1;
            if waits > 10_000 {
                unsafe { wg::wgpuBufferRelease(buffer) };
                return Err(FfiError::new(
                    FfiCode::InvalidArgument,
                    "render_texture_read_rgba8: the buffer map never completed; this is an engine or provider bug",
                ));
            }
        };
        if status != wg::WGPUMapAsyncStatus_WGPUMapAsyncStatus_Success {
            unsafe { wg::wgpuBufferRelease(buffer) };
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_texture_read_rgba8: the buffer map failed with status {status}: {message}"
                ),
            ));
        }
        // Repack strided rows into the caller's tight buffer. Deliberately NOT wgpuBufferReadMappedRange (the header's wasm-preferred accessor): wgpu-native v29 panics todo!() on it inside a C frame, which is an instant abort -- revisit when the pin moves.
        let mapped = unsafe { wg::wgpuBufferGetConstMappedRange(buffer, 0, buffer_size as usize) };
        if mapped.is_null() {
            unsafe {
                wg::wgpuBufferUnmap(buffer);
                wg::wgpuBufferRelease(buffer);
            }
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                "render_texture_read_rgba8: the mapped range came back null despite a successful map",
            ));
        }
        let row_bytes = width as usize * 4;
        for row in 0..height as usize {
            unsafe {
                std::ptr::copy_nonoverlapping(
                    mapped.cast::<u8>().add(row * bytes_per_row as usize),
                    pixels[row * row_bytes..].as_mut_ptr(),
                    row_bytes,
                );
            }
        }
        unsafe {
            wg::wgpuBufferUnmap(buffer);
            wg::wgpuBufferRelease(buffer);
        }
        Ok(())
    }

    /// Destroys a texture, releasing its GPU object immediately rather than at demesne teardown.
    fn destroy(self) {}
}

impl EncoderEntry {
    /// Creates a command encoder. Returns the null handle -- reason logged -- when the demesne has no ready render device.
    fn create(ctx: EncoderCtx<'_>) -> Option<EncoderEntry> {
        let Some((_adapter, device, _queue)) = ctx.ready else {
            log::error!(
                "render_encoder_create: demesne {:#x} has no ready render device; returning the null handle",
                ctx.demesne.raw()
            );
            return None;
        };
        let encoder = unsafe { wg::wgpuDeviceCreateCommandEncoder(device, ptr::null()) };
        Some(EncoderEntry { encoder })
    }

    /// Records a render pass onto the encoder that clears the texture to the given color and ends immediately. (A pass-encoder handle with zero recordable operations until draws exist would be speculative API; this is the honest v0 collapse.)
    // The four color components push the rid+ctx method shape past clippy's argument limit; a color struct before draws exist would be speculative API.
    #[allow(clippy::too_many_arguments)]
    fn clear_pass(
        &mut self,
        _encoder: Rid<handle::Encoder>,
        ctx: EncoderCtx<'_>,
        texture: Rid<handle::Texture>,
        r: f64,
        g: f64,
        b: f64,
        a: f64,
    ) -> Result<(), FfiError> {
        // The sibling-registry reference in the ctx (the split borrow) is what resolves the texture here.
        let view = ctx
            .textures
            .try_get(texture)
            .map_err(|why| {
                FfiError::new(
                    FfiCode::InvalidArgument,
                    format!("invalid texture handle {:#x}: {why}", texture.raw()),
                )
            })?
            .view;
        let attachment = wg::WGPURenderPassColorAttachment {
            nextInChain: ptr::null_mut(),
            view,
            depthSlice: wg::WGPU_DEPTH_SLICE_UNDEFINED,
            resolveTarget: ptr::null_mut(),
            loadOp: wg::WGPULoadOp_WGPULoadOp_Clear,
            storeOp: wg::WGPUStoreOp_WGPUStoreOp_Store,
            clearValue: wg::WGPUColor { r, g, b, a },
        };
        let descriptor = wg::WGPURenderPassDescriptor {
            nextInChain: ptr::null_mut(),
            label: null_string_view(),
            colorAttachmentCount: 1,
            colorAttachments: &attachment,
            depthStencilAttachment: ptr::null(),
            occlusionQuerySet: ptr::null_mut(),
            timestampWrites: ptr::null(),
        };
        unsafe {
            let pass = wg::wgpuCommandEncoderBeginRenderPass(self.encoder, &descriptor);
            wg::wgpuRenderPassEncoderEnd(pass);
            wg::wgpuRenderPassEncoderRelease(pass);
        }
        Ok(())
    }

    /// Finishes the encoder and submits it to the demesne's queue; the encoder handle is consumed and becomes stale.
    fn submit(self, _encoder: Rid<handle::Encoder>, ctx: EncoderCtx<'_>) {
        let (_adapter, _device, queue) = ctx.ready.expect("a live encoder implies a ready device");
        unsafe {
            let commands = wg::wgpuCommandEncoderFinish(self.encoder, ptr::null());
            wg::wgpuQueueSubmit(queue, 1, &commands);
            wg::wgpuCommandBufferRelease(commands);
        }
        // `self` goes out of scope here; its Drop releases the encoder object.
    }
}

/// Creates a render-target texture (RGBA8Unorm, renderable and copy-readable), owned by the demesne and released with it unless destroyed earlier. Returns the null handle -- with the reason logged -- when the demesne has no ready render device.
#[buckminster_export(ret_names(texture))]
fn render_texture_create(
    demesne: Rid<core_handle::Demesne>,
    width: u32,
    height: u32,
) -> Result<Rid<handle::Texture>, FfiError> {
    with_demesne(demesne, |d| {
        object_access_check(d, "render_texture_create")?;
        let Some((registry, ctx)) = crate::render::texture_children(demesne, d) else {
            log::error!(
                "render_texture_create: demesne {:#x} has no render state; returning the null handle",
                demesne.raw()
            );
            return Ok(Rid::NULL);
        };
        let Some(entry) = TextureEntry::create(ctx, width, height) else {
            return Ok(Rid::NULL);
        };
        Ok(registry.insert(entry))
    })
}

/// Destroys a texture, releasing its GPU object immediately rather than at demesne teardown.
#[buckminster_export]
fn render_texture_destroy(
    demesne: Rid<core_handle::Demesne>,
    texture: Rid<handle::Texture>,
) -> Result<(), FfiError> {
    with_demesne(demesne, |d| {
        object_access_check(d, "render_texture_destroy")?;
        let Some((registry, _ctx)) = crate::render::texture_children(demesne, d) else {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_texture_destroy: demesne {:#x} has no render state",
                    demesne.raw()
                ),
            ));
        };
        let entry = registry.remove(texture).map_err(|why| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!("invalid texture handle {:#x}: {why}", texture.raw()),
            )
        })?;
        entry.destroy();
        Ok(())
    })
}

/// Reads a texture back as tightly-packed RGBA8 bytes, blocking until the GPU completes. Native-only: the browser cannot block on a buffer map, so this exists for tests and tooling (readback never feeds sim -- the Determinism rules).
#[buckminster_export]
fn render_texture_read_rgba8(
    demesne: Rid<core_handle::Demesne>,
    texture: Rid<handle::Texture>,
    pixels: &mut [u8],
) -> Result<(), FfiError> {
    with_demesne(demesne, |d| {
        object_access_check(d, "render_texture_read_rgba8")?;
        let Some((registry, ctx)) = crate::render::texture_children(demesne, d) else {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_texture_read_rgba8: demesne {:#x} has no render state",
                    demesne.raw()
                ),
            ));
        };
        let entry = registry.try_get_mut(texture).map_err(|why| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!("invalid texture handle {:#x}: {why}", texture.raw()),
            )
        })?;
        entry.read_rgba8(texture, ctx, pixels)
    })
}

/// Creates a command encoder. Returns the null handle -- reason logged -- when the demesne has no ready render device.
#[buckminster_export(ret_names(encoder))]
fn render_encoder_create(
    demesne: Rid<core_handle::Demesne>,
) -> Result<Rid<handle::Encoder>, FfiError> {
    with_demesne(demesne, |d| {
        object_access_check(d, "render_encoder_create")?;
        let Some((registry, ctx)) = crate::render::encoder_children(demesne, d) else {
            log::error!(
                "render_encoder_create: demesne {:#x} has no render state; returning the null handle",
                demesne.raw()
            );
            return Ok(Rid::NULL);
        };
        let Some(entry) = EncoderEntry::create(ctx) else {
            return Ok(Rid::NULL);
        };
        Ok(registry.insert(entry))
    })
}

/// Records a render pass onto the encoder that clears the texture to the given color and ends immediately. (A pass-encoder handle with zero recordable operations until draws exist would be speculative API; this is the honest v0 collapse.)
#[buckminster_export]
fn render_encoder_clear_pass(
    demesne: Rid<core_handle::Demesne>,
    encoder: Rid<handle::Encoder>,
    texture: Rid<handle::Texture>,
    r: f64,
    g: f64,
    b: f64,
    a: f64,
) -> Result<(), FfiError> {
    with_demesne(demesne, |d| {
        object_access_check(d, "render_encoder_clear_pass")?;
        let Some((registry, ctx)) = crate::render::encoder_children(demesne, d) else {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_encoder_clear_pass: demesne {:#x} has no render state",
                    demesne.raw()
                ),
            ));
        };
        let entry = registry.try_get_mut(encoder).map_err(|why| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!("invalid encoder handle {:#x}: {why}", encoder.raw()),
            )
        })?;
        entry.clear_pass(encoder, ctx, texture, r, g, b, a)
    })
}

/// Finishes the encoder and submits it to the demesne's queue; the encoder handle is consumed and becomes stale.
#[buckminster_export]
fn render_encoder_submit(
    demesne: Rid<core_handle::Demesne>,
    encoder: Rid<handle::Encoder>,
) -> Result<(), FfiError> {
    with_demesne(demesne, |d| {
        object_access_check(d, "render_encoder_submit")?;
        let Some((registry, ctx)) = crate::render::encoder_children(demesne, d) else {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_encoder_submit: demesne {:#x} has no render state",
                    demesne.raw()
                ),
            ));
        };
        let entry = registry.remove(encoder).map_err(|why| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!("invalid encoder handle {:#x}: {why}", encoder.raw()),
            )
        })?;
        entry.submit(encoder, ctx);
        Ok(())
    })
}

// The readback map completion slot: plain data (no raw handles), so Send derives and no unsafe impl is needed.
#[derive(Default)]
struct MapDone {
    result: Option<(wg::WGPUMapAsyncStatus, String)>,
}

unsafe extern "C" fn buffer_map_done(
    status: wg::WGPUMapAsyncStatus,
    message: wg::WGPUStringView,
    userdata1: *mut c_void,
    _userdata2: *mut c_void,
) {
    // Same exactly-once Arc accounting and no-unwind rule as the init completion callbacks (render.rs).
    let outcome = catch_unwind(|| {
        let slot = unsafe { Arc::from_raw(userdata1.cast::<Mutex<MapDone>>()) };
        let message = crate::render::string_view_owned(message);
        slot.lock()
            .expect("readback map slot poisoned: a panic escaped the map callback")
            .result = Some((status, message));
    });
    if outcome.is_err() {
        eprintln!(
            "[buckminster:render] panic inside the buffer-map callback; the readback in progress is suspect"
        );
    }
}

// Native-only (the crate is native-only until M7, and readback stays native regardless); the run needs a WebGPU adapter -- CI installs mesa-vulkan-drivers.
#[cfg(test)]
#[cfg(not(target_os = "emscripten"))]
mod tests {
    use std::sync::mpsc;

    use buckminster_core::demesne::{demesne_create, demesne_destroy};

    use crate::render::render_init_start;
    use crate::render::render_pump;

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

    // The whole v0 surface end to end: create, clear, submit, read back, and check the actual pixels. This is the proto-golden test item 3 formalizes into image-compare infrastructure.
    #[test]
    fn clear_submits_and_reads_back_the_color() {
        let demesne = ready_demesne();
        let texture = ok(
            render_texture_create(demesne, 7, 5),
            "texture create failed",
        );
        assert!(
            !texture.is_null(),
            "texture create fail-softed unexpectedly"
        );
        let encoder = ok(render_encoder_create(demesne), "encoder create failed");
        ok(
            render_encoder_clear_pass(demesne, encoder, texture, 0.5, 0.25, 1.0, 1.0),
            "clear pass failed",
        );
        ok(render_encoder_submit(demesne, encoder), "submit failed");
        // 7 wide so bytesPerRow (28) != the 256-aligned stride: the repack path is exercised, not just the aligned case.
        let mut pixels = vec![0u8; 7 * 5 * 4];
        ok(
            render_texture_read_rgba8(demesne, texture, &mut pixels),
            "readback failed",
        );
        for (index, pixel) in pixels.chunks_exact(4).enumerate() {
            // Unorm conversion rounding is implementation-latitude; a 1-step tolerance pins the color without pinning the rounding mode.
            assert!(
                pixel[0].abs_diff(128) <= 1,
                "pixel {index} red was {}",
                pixel[0]
            );
            assert!(
                pixel[1].abs_diff(64) <= 1,
                "pixel {index} green was {}",
                pixel[1]
            );
            assert_eq!(pixel[2], 255, "pixel {index} blue");
            assert_eq!(pixel[3], 255, "pixel {index} alpha");
        }
        ok(
            render_texture_destroy(demesne, texture),
            "texture destroy failed",
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    #[test]
    fn texture_create_without_ready_device_is_null_plus_log() {
        let demesne = ok(demesne_create(), "demesne create failed");
        let texture = ok(
            render_texture_create(demesne, 4, 4),
            "texture create errored instead of fail-softing",
        );
        assert!(
            texture.is_null(),
            "a demesne with no render device must yield the null handle"
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    #[test]
    fn null_and_stale_handles_are_loud() {
        let demesne = ready_demesne();
        let error = render_texture_destroy(demesne, Rid::NULL)
            .expect_err("the null handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let texture = ok(
            render_texture_create(demesne, 4, 4),
            "texture create failed",
        );
        ok(
            render_texture_destroy(demesne, texture),
            "texture destroy failed",
        );
        let error =
            render_texture_destroy(demesne, texture).expect_err("a destroyed handle must be stale");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Under nested storage a foreign handle fails the other demesne's allocator-id check -- structurally, before any entry is touched.
    #[test]
    fn foreign_handles_are_rejected_by_the_other_registry() {
        let owner = ready_demesne();
        let other = ready_demesne();
        let texture = ok(render_texture_create(owner, 4, 4), "texture create failed");
        let error =
            render_texture_destroy(other, texture).expect_err("a foreign handle must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        assert!(
            error.message.contains("belongs to"),
            "the mismatch should name the owning allocator: {}",
            error.message
        );
        // The rejected destroy must not have removed the entry from its real owner.
        ok(
            render_texture_destroy(owner, texture),
            "the owner's destroy must still work",
        );
        ok(demesne_destroy(owner), "owner demesne destroy failed");
        ok(demesne_destroy(other), "other demesne destroy failed");
    }

    // The one handle lookup a BODY does rather than a wrapper: clear_pass resolves its texture through the ctx's split-borrowed sibling registry, so its error arm gets its own pin.
    #[test]
    fn clear_pass_rejects_null_stale_and_foreign_textures() {
        let demesne = ready_demesne();
        let encoder = ok(render_encoder_create(demesne), "encoder create failed");
        let error = render_encoder_clear_pass(demesne, encoder, Rid::NULL, 0.0, 0.0, 0.0, 1.0)
            .expect_err("a null texture must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let texture = ok(
            render_texture_create(demesne, 4, 4),
            "texture create failed",
        );
        ok(
            render_texture_destroy(demesne, texture),
            "texture destroy failed",
        );
        let error = render_encoder_clear_pass(demesne, encoder, texture, 0.0, 0.0, 0.0, 1.0)
            .expect_err("a stale texture must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let other = ready_demesne();
        let foreign = ok(
            render_texture_create(other, 4, 4),
            "foreign texture create failed",
        );
        let error = render_encoder_clear_pass(demesne, encoder, foreign, 0.0, 0.0, 0.0, 1.0)
            .expect_err("a foreign texture must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(
            render_texture_destroy(other, foreign),
            "foreign texture destroy failed",
        );
        ok(render_encoder_submit(demesne, encoder), "submit failed");
        ok(demesne_destroy(demesne), "demesne destroy failed");
        ok(demesne_destroy(other), "other demesne destroy failed");
    }

    // Submit consumes: the entry is removed before dispatch, so a second submit is a stale-handle lifecycle error, never a double release.
    #[test]
    fn double_submit_is_stale_not_double_release() {
        let demesne = ready_demesne();
        let encoder = ok(render_encoder_create(demesne), "encoder create failed");
        ok(
            render_encoder_submit(demesne, encoder),
            "first submit failed",
        );
        let error =
            render_encoder_submit(demesne, encoder).expect_err("a consumed encoder must be stale");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    #[test]
    fn wrong_size_readback_buffer_is_invalid_argument() {
        let demesne = ready_demesne();
        let texture = ok(
            render_texture_create(demesne, 4, 4),
            "texture create failed",
        );
        let mut pixels = vec![0u8; 4 * 4 * 4 - 1];
        let error = render_texture_read_rgba8(demesne, texture, &mut pixels)
            .expect_err("a wrong-size buffer must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Undestroyed children must not outlive their demesne: teardown drops the nested registries and the entry Drop impls release the GPU objects -- observed through a texture entry's test-only drop probe. The allocator leak reports this deliberately provokes on stderr are the intended diagnostic for the lazy path.
    #[test]
    fn demesne_teardown_releases_children() {
        let demesne = ready_demesne();
        let texture = ok(
            render_texture_create(demesne, 4, 4),
            "texture create failed",
        );
        let _encoder = ok(render_encoder_create(demesne), "encoder create failed");
        let (probe_tx, probe_rx) = mpsc::channel();
        ok(
            with_demesne(demesne, |d| {
                let (registry, _ctx) = crate::render::texture_children(demesne, d)
                    .expect("a ready demesne has render state");
                registry
                    .try_get_mut(texture)
                    .expect("the texture was just created")
                    .drop_probe = Some(probe_tx);
                Ok(())
            }),
            "probe injection failed",
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
        probe_rx
            .try_recv()
            .expect("the texture entry must drop at demesne teardown");
    }
}
