//! RLL resources: buffers, textures and their views, shader modules and render pipelines, each created on the device from a descriptor and ended by Destroy, plus the native-only blocking texture readback goldens use.
//!
//! Storage is nested-in-parent: each demesne's RenderState (render.rs) owns one RidAllocator per child type, so a foreign demesne's handle fails the allocator-id check, and an undestroyed child is released with its demesne and reported by the allocator's leak report. Every export body runs under the demesne mutex (with_demesne), which serializes all access to that demesne's children. #[buckminster_object] generates the wrappers and exports around the entry methods.
//!
//! Error convention: every call runs inside the device's error scopes (render.rs's DeviceScope), so what WebGPU validates (sizes, usages, formats, shader source) fails the call that caused it with FfiCode::Validation, and the provider's own reasons are left to it rather than pre-checked here. Caller bugs WebGPU can't see (a never-initialized demesne, stale or foreign handles, a wrong-size readback buffer) are InvalidArgument; a provider failing what it promised (a readback map that never completes) is External.

use std::ffi::c_void;
use std::panic::catch_unwind;
use std::ptr;
use std::sync::{Arc, Mutex};

use buckminster_core::ffi::{FfiCode, FfiError, buckminster_object};
use buckminster_core::rid::Rid;
use buckminster_webgpu_sys::webgpu as wg;

use crate::handle;
use crate::render::RenderDevice;
use crate::render::{DeviceCtx, PipelineCtx, TextureCtx, TextureViewCtx, resolve};
use crate::vocab::{
    RenderBufferDescriptor, RenderPipelineDescriptor, RenderShaderModuleDescriptor,
    RenderTextureDescriptor, RenderTextureFormat, buffer_usage_to_wgpu, no_label, string_view,
    texture_usage_to_wgpu,
};

// Rule for every entry type in this crate: Drop is the single release site, so consume bodies release only what they create and destroy bodies are empty. Releases are null-guarded for test dummies, since the release fns are not documented null-tolerant.
pub(crate) struct BufferEntry {
    pub(crate) buffer: wg::WGPUBuffer,
    size: u64,
}
// Raw wgpu handles; same justification as RenderCore.
unsafe impl Send for BufferEntry {}

impl Drop for BufferEntry {
    fn drop(&mut self) {
        if !self.buffer.is_null() {
            unsafe { wg::wgpuBufferRelease(self.buffer) };
        }
    }
}

/// A block of GPU memory: vertex data, or a copy source or destination.
#[buckminster_object(prefix = render_buffer, marker = crate::handle::Buffer, access = crate::render::buffer_children, scope = crate::render::DeviceScope, cs_class)]
impl BufferEntry {
    /// Creates a buffer.
    #[object(create(on = RenderDevice, name = create_buffer))]
    fn create(
        ctx: DeviceCtx,
        descriptor: RenderBufferDescriptor<'_>,
    ) -> Result<BufferEntry, FfiError> {
        let gpu = ctx.ready("render_buffer_create")?;
        let raw = wg::WGPUBufferDescriptor {
            nextInChain: ptr::null_mut(),
            label: no_label(),
            usage: buffer_usage_to_wgpu(descriptor.usage),
            size: descriptor.size,
            mappedAtCreation: 0,
        };
        let buffer = unsafe { wg::wgpuDeviceCreateBuffer(gpu.device, &raw) };
        Ok(BufferEntry {
            buffer,
            size: descriptor.size,
        })
    }

    /// The size in bytes.
    #[object(getter)]
    #[expect(unused_variables)]
    fn size(&mut self, buffer: Rid<handle::Buffer>, ctx: DeviceCtx) -> u64 {
        self.size
    }

    /// Destroys the buffer, releasing it now rather than at demesne teardown.
    #[object(destroy)]
    fn destroy(self) {}
}

pub(crate) struct TextureEntry {
    pub(crate) texture: wg::WGPUTexture,
    width: u32,
    height: u32,
    format: RenderTextureFormat,
    #[cfg(test)]
    pub(crate) drop_probe: Option<std::sync::mpsc::Sender<()>>,
}
unsafe impl Send for TextureEntry {}

impl Drop for TextureEntry {
    fn drop(&mut self) {
        if !self.texture.is_null() {
            unsafe { wg::wgpuTextureRelease(self.texture) };
        }
        #[cfg(test)]
        if let Some(probe) = &self.drop_probe {
            probe.send(()).expect("texture drop probe has no receiver");
        }
    }
}

impl TextureEntry {
    pub(crate) fn new(
        texture: wg::WGPUTexture,
        width: u32,
        height: u32,
        format: RenderTextureFormat,
    ) -> TextureEntry {
        TextureEntry {
            texture,
            width,
            height,
            format,
            #[cfg(test)]
            drop_probe: None,
        }
    }
}

/// A two-dimensional texture: a render target, or a surface's current frame.
#[buckminster_object(prefix = render_texture, marker = crate::handle::Texture, access = crate::render::texture_children, scope = crate::render::DeviceScope, cs_class)]
impl TextureEntry {
    /// Creates a texture.
    #[object(create(on = RenderDevice, name = create_texture))]
    fn create(
        ctx: TextureCtx<'_>,
        descriptor: RenderTextureDescriptor<'_>,
    ) -> Result<TextureEntry, FfiError> {
        let gpu = ctx.device.ready("render_texture_create")?;
        let raw = wg::WGPUTextureDescriptor {
            nextInChain: ptr::null_mut(),
            label: no_label(),
            usage: texture_usage_to_wgpu(descriptor.usage),
            dimension: wg::WGPUTextureDimension_WGPUTextureDimension_2D,
            size: wg::WGPUExtent3D {
                width: descriptor.width,
                height: descriptor.height,
                depthOrArrayLayers: 1,
            },
            format: descriptor.format.to_wgpu(),
            mipLevelCount: 1,
            sampleCount: 1,
            viewFormatCount: 0,
            viewFormats: ptr::null(),
        };
        let texture = unsafe { wg::wgpuDeviceCreateTexture(gpu.device, &raw) };
        Ok(TextureEntry::new(
            texture,
            descriptor.width,
            descriptor.height,
            descriptor.format,
        ))
    }

    /// The surface's texture to render this frame into, or null when there is no frame to render (the surface is parked at zero size, occluded, or mid-resize): skip the frame. Call Present once the frame's work is submitted, and Destroy the texture after. Fails when the surface was never configured or already has a frame out.
    #[object(create(on = surface, name = get_current_texture, optional))]
    fn current(
        ctx: TextureCtx<'_>,
        surface: Rid<handle::Surface>,
    ) -> Result<Option<TextureEntry>, FfiError> {
        let gpu = ctx.device.live();
        let entry = ctx.surfaces.try_get_mut(surface).map_err(|why| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_texture_current: invalid surface handle {:#x}: {why}",
                    surface.raw()
                ),
            )
        })?;
        entry.acquire(surface, gpu)
    }

    /// The width in pixels.
    #[object(getter)]
    #[expect(unused_variables)]
    fn width(&mut self, texture: Rid<handle::Texture>, ctx: TextureCtx<'_>) -> u32 {
        self.width
    }

    /// The height in pixels.
    #[object(getter)]
    #[expect(unused_variables)]
    fn height(&mut self, texture: Rid<handle::Texture>, ctx: TextureCtx<'_>) -> u32 {
        self.height
    }

    /// The texel format.
    #[object(getter)]
    #[expect(unused_variables)]
    fn format(
        &mut self,
        texture: Rid<handle::Texture>,
        ctx: TextureCtx<'_>,
    ) -> RenderTextureFormat {
        self.format
    }

    /// Reads an RGBA8 texture (made with CopySrc usage) back as tightly-packed bytes, blocking until the GPU completes. Native-only, since the browser cannot block on a buffer map: for goldens and tooling, never sim input, and WebGPU has no counterpart (it maps buffers instead).
    #[object(internal)]
    #[expect(unused_variables)]
    fn read_rgba8(
        &mut self,
        texture: Rid<handle::Texture>,
        ctx: TextureCtx<'_>,
        pixels: &mut [u8],
    ) -> Result<(), FfiError> {
        let gpu = ctx.device.live();
        let instance = ctx.device.instance;
        let (raw_texture, width, height) = (self.texture, self.width, self.height);
        // The copy moves raw texels, so any other format would come back as wrong bytes rather than an error.
        if !matches!(
            self.format,
            RenderTextureFormat::Rgba8Unorm | RenderTextureFormat::Rgba8UnormSrgb
        ) {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_texture_read_rgba8: the texture is {:?}; readback takes Rgba8Unorm or Rgba8UnormSrgb",
                    self.format
                ),
            ));
        }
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
        read_rgba8(
            gpu.device,
            gpu.queue,
            instance,
            raw_texture,
            width,
            height,
            pixels,
        )
    }

    /// Destroys the texture, releasing it now rather than at demesne teardown. A surface frame is destroyed after Present.
    #[object(destroy)]
    fn destroy(self) {}
}

pub(crate) struct TextureViewEntry {
    pub(crate) view: wg::WGPUTextureView,
}
unsafe impl Send for TextureViewEntry {}

impl Drop for TextureViewEntry {
    fn drop(&mut self) {
        if !self.view.is_null() {
            unsafe { wg::wgpuTextureViewRelease(self.view) };
        }
    }
}

/// A view of a texture, which render passes draw into.
#[buckminster_object(prefix = render_texture_view, marker = crate::handle::TextureView, access = crate::render::texture_view_children, scope = crate::render::DeviceScope, cs_class)]
impl TextureViewEntry {
    /// Creates a view of the whole texture in its own format.
    #[object(create(on = texture, name = create_view))]
    fn create(
        ctx: TextureViewCtx<'_>,
        texture: Rid<handle::Texture>,
    ) -> Result<TextureViewEntry, FfiError> {
        let found = resolve(
            ctx.textures,
            texture,
            "render_texture_view_create",
            "texture",
        )?;
        let view = unsafe { wg::wgpuTextureCreateView(found.texture, ptr::null()) };
        Ok(TextureViewEntry { view })
    }

    /// Destroys the view, releasing it now rather than at demesne teardown.
    #[object(destroy)]
    fn destroy(self) {}
}

pub(crate) struct ShaderModuleEntry {
    pub(crate) module: wg::WGPUShaderModule,
}
unsafe impl Send for ShaderModuleEntry {}

impl Drop for ShaderModuleEntry {
    fn drop(&mut self) {
        if !self.module.is_null() {
            unsafe { wg::wgpuShaderModuleRelease(self.module) };
        }
    }
}

/// Compiled shader code that pipelines take their stages from.
#[buckminster_object(prefix = render_shader_module, marker = crate::handle::ShaderModule, access = crate::render::shader_module_children, scope = crate::render::DeviceScope, cs_class)]
impl ShaderModuleEntry {
    /// Creates a shader module from WGSL source; a source the provider rejects fails the call with its diagnostics.
    #[object(create(on = RenderDevice, name = create_shader_module))]
    fn create(
        ctx: DeviceCtx,
        descriptor: RenderShaderModuleDescriptor<'_>,
    ) -> Result<ShaderModuleEntry, FfiError> {
        let gpu = ctx.ready("render_shader_module_create")?;
        let mut source = wg::WGPUShaderSourceWGSL {
            chain: wg::WGPUChainedStruct {
                next: ptr::null_mut(),
                sType: wg::WGPUSType_WGPUSType_ShaderSourceWGSL,
            },
            code: string_view(descriptor.code),
        };
        let raw = wg::WGPUShaderModuleDescriptor {
            nextInChain: &raw mut source.chain,
            label: no_label(),
        };
        let module = unsafe { wg::wgpuDeviceCreateShaderModule(gpu.device, &raw) };
        Ok(ShaderModuleEntry { module })
    }

    /// Destroys the module, releasing it now rather than at demesne teardown; pipelines made from it keep working.
    #[object(destroy)]
    fn destroy(self) {}
}

pub(crate) struct RenderPipelineEntry {
    pub(crate) pipeline: wg::WGPURenderPipeline,
}
unsafe impl Send for RenderPipelineEntry {}

impl Drop for RenderPipelineEntry {
    fn drop(&mut self) {
        if !self.pipeline.is_null() {
            unsafe { wg::wgpuRenderPipelineRelease(self.pipeline) };
        }
    }
}

/// The fixed-function and shader state of a draw.
#[buckminster_object(prefix = render_pipeline, marker = crate::handle::RenderPipeline, access = crate::render::render_pipeline_children, scope = crate::render::DeviceScope, cs_class)]
impl RenderPipelineEntry {
    /// Creates a render pipeline.
    #[object(create(on = RenderDevice, name = create_render_pipeline))]
    fn create(
        ctx: PipelineCtx<'_>,
        descriptor: RenderPipelineDescriptor<'_>,
    ) -> Result<RenderPipelineEntry, FfiError> {
        const CALL: &str = "render_pipeline_create";
        let gpu = ctx.device.ready(CALL)?;
        // Every array webgpu.h points into lives in a local that outlives the create call.
        let vertex = descriptor.vertex;
        let vertex_module =
            resolve(ctx.modules, vertex.module, CALL, "vertex shader module")?.module;
        let attributes: Vec<Vec<wg::WGPUVertexAttribute>> = vertex
            .buffers
            .iter()
            .map(|layout| {
                layout
                    .attributes
                    .iter()
                    .map(|attribute| wg::WGPUVertexAttribute {
                        nextInChain: ptr::null_mut(),
                        format: attribute.format.to_wgpu(),
                        offset: attribute.offset,
                        shaderLocation: attribute.shader_location,
                    })
                    .collect()
            })
            .collect();
        let buffers: Vec<wg::WGPUVertexBufferLayout> = vertex
            .buffers
            .iter()
            .zip(&attributes)
            .map(|(layout, attributes)| wg::WGPUVertexBufferLayout {
                nextInChain: ptr::null_mut(),
                stepMode: layout.step_mode.to_wgpu(),
                arrayStride: layout.array_stride,
                attributeCount: attributes.len(),
                attributes: attributes.as_ptr(),
            })
            .collect();
        let fragment_parts = match descriptor.fragment {
            None => None,
            Some(fragment) => {
                let module =
                    resolve(ctx.modules, fragment.module, CALL, "fragment shader module")?.module;
                let targets: Vec<wg::WGPUColorTargetState> = fragment
                    .targets
                    .iter()
                    .map(|target| wg::WGPUColorTargetState {
                        nextInChain: ptr::null_mut(),
                        format: target.format.to_wgpu(),
                        blend: ptr::null(),
                        writeMask: wg::WGPUColorWriteMask_All,
                    })
                    .collect();
                Some((module, fragment.entry_point, targets))
            }
        };
        let fragment = fragment_parts
            .as_ref()
            .map(|(module, entry_point, targets)| wg::WGPUFragmentState {
                nextInChain: ptr::null_mut(),
                module: *module,
                entryPoint: string_view(entry_point),
                constantCount: 0,
                constants: ptr::null(),
                targetCount: targets.len(),
                targets: targets.as_ptr(),
            });
        let raw = wg::WGPURenderPipelineDescriptor {
            nextInChain: ptr::null_mut(),
            label: no_label(),
            // Null is WebGPU's `auto`: the layout is derived from the shaders.
            layout: ptr::null_mut(),
            vertex: wg::WGPUVertexState {
                nextInChain: ptr::null_mut(),
                module: vertex_module,
                entryPoint: string_view(vertex.entry_point),
                constantCount: 0,
                constants: ptr::null(),
                bufferCount: buffers.len(),
                buffers: buffers.as_ptr(),
            },
            primitive: wg::WGPUPrimitiveState {
                nextInChain: ptr::null_mut(),
                topology: descriptor.primitive.topology.to_wgpu(),
                stripIndexFormat: wg::WGPUIndexFormat_WGPUIndexFormat_Undefined,
                frontFace: wg::WGPUFrontFace_WGPUFrontFace_CCW,
                cullMode: wg::WGPUCullMode_WGPUCullMode_None,
                unclippedDepth: 0,
            },
            depthStencil: ptr::null(),
            multisample: wg::WGPUMultisampleState {
                nextInChain: ptr::null_mut(),
                count: 1,
                mask: u32::MAX,
                alphaToCoverageEnabled: 0,
            },
            fragment: fragment.as_ref().map_or(ptr::null(), |fragment| {
                fragment as *const wg::WGPUFragmentState
            }),
        };
        let pipeline = unsafe { wg::wgpuDeviceCreateRenderPipeline(gpu.device, &raw) };
        Ok(RenderPipelineEntry { pipeline })
    }

    /// Destroys the pipeline, releasing it now rather than at demesne teardown.
    #[object(destroy)]
    fn destroy(self) {}
}

// The blocking readback behind TextureEntry::read_rgba8: copy into a mappable staging buffer, map it, and repack its 256-aligned rows tightly.
fn read_rgba8(
    device: wg::WGPUDevice,
    queue: wg::WGPUQueue,
    instance: wg::WGPUInstance,
    raw_texture: wg::WGPUTexture,
    width: u32,
    height: u32,
    pixels: &mut [u8],
) -> Result<(), FfiError> {
    let bytes_per_row = (width * 4).div_ceil(256) * 256;
    let buffer_size = bytes_per_row as u64 * height as u64;
    let buffer_descriptor = wg::WGPUBufferDescriptor {
        nextInChain: ptr::null_mut(),
        label: no_label(),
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
    // DevicePoll(wait) blocks until queue progress and ProcessEvents delivers the callback; the bound turns a lost completion into an error instead of a spin.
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
                FfiCode::External,
                "render_texture_read_rgba8: the buffer map never completed",
            ));
        }
    };
    if status != wg::WGPUMapAsyncStatus_WGPUMapAsyncStatus_Success {
        unsafe { wg::wgpuBufferRelease(buffer) };
        // Error or Aborted on the engine's own request usually follows a rejected copy (a texture without CopySrc usage, or of another format); the call's error scope reports that as Validation, which outranks this External.
        return Err(FfiError::new(
            FfiCode::External,
            format!(
                "render_texture_read_rgba8: the buffer map failed with status {status}: {message}"
            ),
        ));
    }
    // Not wgpuBufferReadMappedRange (the header's wasm-preferred accessor): wgpu-native v29 panics todo!() on it inside a C frame, an instant abort. Revisit when the pin moves.
    let mapped = unsafe { wg::wgpuBufferGetConstMappedRange(buffer, 0, buffer_size as usize) };
    if mapped.is_null() {
        unsafe {
            wg::wgpuBufferUnmap(buffer);
            wg::wgpuBufferRelease(buffer);
        }
        return Err(FfiError::new(
            FfiCode::External,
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

// No raw handles, so Send derives.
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

// Native-only like the rest of the crate (readback stays native regardless); needs a WebGPU adapter (GPU-less CI runs on lavapipe, which test-all's windowed-smoke prerequisites install).
#[cfg(test)]
#[cfg(not(target_os = "emscripten"))]
mod tests {
    use std::marker::PhantomData;
    use std::sync::mpsc;

    use buckminster_core::demesne::{demesne_create, demesne_destroy, with_demesne};
    use buckminster_core::ffi::Flags;
    use buckminster_core::ffi::desc::DescList;
    use buckminster_core::handle as core_handle;

    use super::*;
    use crate::command::{
        render_command_buffer_finish, render_command_encoder_create, render_pass_encoder_begin,
        render_pass_encoder_draw, render_pass_encoder_end, render_queue_submit,
    };
    use crate::render::{RenderInitStatus, render_init_start, render_pump};
    use crate::vocab::{
        RenderColor, RenderLoadOp, RenderPassColorAttachment, RenderPassDescriptor, RenderStoreOp,
        RenderTextureUsage,
    };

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

    fn target(
        demesne: Rid<core_handle::Demesne>,
        width: u32,
        height: u32,
    ) -> Result<Rid<handle::Texture>, FfiError> {
        render_texture_create(
            demesne,
            RenderTextureDescriptor {
                width,
                height,
                format: RenderTextureFormat::Rgba8Unorm,
                usage: Flags::from(RenderTextureUsage::RenderAttachment)
                    | RenderTextureUsage::CopySrc,
                lifetime: PhantomData,
            },
        )
    }

    fn color(r: f64, g: f64, b: f64, a: f64) -> RenderColor<'static> {
        RenderColor {
            r,
            g,
            b,
            a,
            lifetime: PhantomData,
        }
    }

    // A clear-only pass, end to end through the public tier, checking the actual pixels.
    #[buckminster_test_support::test]
    fn clear_pass_submits_and_reads_back_the_color() {
        let demesne = ready_demesne();
        let texture = ok(target(demesne, 7, 5), "texture create failed");
        let view = ok(
            render_texture_view_create(demesne, texture),
            "view create failed",
        );
        let encoder = ok(
            render_command_encoder_create(demesne),
            "encoder create failed",
        );
        let attachments = [RenderPassColorAttachment {
            view,
            load_op: RenderLoadOp::Clear,
            store_op: RenderStoreOp::Store,
            clear_value: color(0.5, 0.25, 1.0, 1.0),
        }];
        let pass = ok(
            render_pass_encoder_begin(
                demesne,
                encoder,
                RenderPassDescriptor {
                    color_attachments: DescList::slice(&attachments),
                },
            ),
            "begin failed",
        );
        ok(render_pass_encoder_end(demesne, pass), "end failed");
        let commands = ok(
            render_command_buffer_finish(demesne, encoder),
            "finish failed",
        );
        ok(render_queue_submit(demesne, &[commands]), "submit failed");
        // 7 wide so bytesPerRow (28) differs from the 256-aligned stride, exercising the repack.
        let mut pixels = vec![0u8; 7 * 5 * 4];
        ok(
            render_texture_read_rgba8(demesne, texture, &mut pixels),
            "readback failed",
        );
        for (index, pixel) in pixels.chunks_exact(4).enumerate() {
            // Unorm rounding is implementation latitude; allow one step.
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
            render_texture_view_destroy(demesne, view),
            "view destroy failed",
        );
        ok(
            render_texture_destroy(demesne, texture),
            "texture destroy failed",
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // WebGPU validates the descriptor, and the call that caused the error reports it; the next call is unaffected.
    #[buckminster_test_support::test]
    fn provider_validation_fails_the_call_that_caused_it() {
        let demesne = ready_demesne();
        let error = target(demesne, 0, 4).expect_err("a zero-size texture is invalid");
        assert_eq!(error.code, FfiCode::Validation, "{}", error.message);
        assert!(
            error.message.starts_with("render_texture_create: "),
            "the message names the call: {}",
            error.message
        );
        let texture = ok(target(demesne, 4, 4), "a valid create after a failed one");
        ok(
            render_texture_destroy(demesne, texture),
            "texture destroy failed",
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Pass commands are validated when the pass ends or the encoder finishes; either way the transients are consumed.
    #[buckminster_test_support::test]
    fn an_invalid_draw_fails_at_end_or_finish_and_both_are_consumed() {
        let demesne = ready_demesne();
        let texture = ok(target(demesne, 4, 4), "texture create failed");
        let view = ok(
            render_texture_view_create(demesne, texture),
            "view create failed",
        );
        let encoder = ok(
            render_command_encoder_create(demesne),
            "encoder create failed",
        );
        let attachments = [RenderPassColorAttachment {
            view,
            load_op: RenderLoadOp::Clear,
            store_op: RenderStoreOp::Store,
            clear_value: color(0.0, 0.0, 0.0, 1.0),
        }];
        let pass = ok(
            render_pass_encoder_begin(
                demesne,
                encoder,
                RenderPassDescriptor {
                    color_attachments: DescList::slice(&attachments),
                },
            ),
            "begin failed",
        );
        // No pipeline is set.
        let draw = render_pass_encoder_draw(demesne, pass, 3, 1, 0, 0);
        let end = render_pass_encoder_end(demesne, pass);
        let finish = render_command_buffer_finish(demesne, encoder);
        let failures: Vec<FfiCode> = [
            draw.err().map(|error| error.code),
            end.err().map(|error| error.code),
            finish.as_ref().err().map(|error| error.code),
        ]
        .into_iter()
        .flatten()
        .collect();
        assert!(
            failures.contains(&FfiCode::Validation),
            "a draw without a pipeline must fail validation somewhere between Draw and Finish"
        );
        assert_eq!(
            render_pass_encoder_end(demesne, pass)
                .expect_err("the pass is consumed")
                .code,
            FfiCode::InvalidArgument
        );
        assert_eq!(
            render_command_buffer_finish(demesne, encoder)
                .expect_err("the encoder is consumed")
                .code,
            FfiCode::InvalidArgument
        );
        if let Ok(commands) = finish {
            assert_eq!(
                render_queue_submit(demesne, &[commands])
                    .expect_err("an invalid command buffer fails submission")
                    .code,
                FfiCode::Validation
            );
        }
        ok(
            render_texture_view_destroy(demesne, view),
            "view destroy failed",
        );
        ok(
            render_texture_destroy(demesne, texture),
            "texture destroy failed",
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Reachable only through the raw FFI: RenderContext hands the device out once Ready.
    #[buckminster_test_support::test]
    fn create_without_a_ready_device_is_invalid_argument() {
        let demesne = ok(demesne_create(), "demesne create failed");
        ok(render_init_start(demesne), "init start failed");
        assert_eq!(
            target(demesne, 4, 4).expect_err("no device yet").code,
            FfiCode::InvalidArgument
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    #[buckminster_test_support::test]
    fn null_stale_and_foreign_handles_are_loud() {
        let owner = ready_demesne();
        let other = ready_demesne();
        let error = render_texture_destroy(owner, Rid::NULL).expect_err("the null handle");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let texture = ok(target(owner, 4, 4), "texture create failed");
        let error = render_texture_view_create(other, texture).expect_err("a foreign handle");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        assert!(
            error.message.contains("belongs to"),
            "the mismatch names the owning allocator: {}",
            error.message
        );
        ok(
            render_texture_destroy(owner, texture),
            "texture destroy failed",
        );
        let error = render_texture_view_create(owner, texture).expect_err("a stale handle");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(owner), "owner demesne destroy failed");
        ok(demesne_destroy(other), "other demesne destroy failed");
    }

    #[buckminster_test_support::test]
    fn readback_refuses_a_format_other_than_rgba8() {
        let demesne = ready_demesne();
        let texture = ok(
            render_texture_create(
                demesne,
                RenderTextureDescriptor {
                    width: 4,
                    height: 4,
                    format: RenderTextureFormat::Bgra8Unorm,
                    usage: Flags::from(RenderTextureUsage::RenderAttachment)
                        | RenderTextureUsage::CopySrc,
                    lifetime: PhantomData,
                },
            ),
            "texture create failed",
        );
        let mut pixels = vec![0u8; 4 * 4 * 4];
        let error = render_texture_read_rgba8(demesne, texture, &mut pixels)
            .expect_err("a BGRA texture must be refused");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    #[buckminster_test_support::test]
    fn wrong_size_readback_buffer_is_invalid_argument() {
        let demesne = ready_demesne();
        let texture = ok(target(demesne, 4, 4), "texture create failed");
        let mut pixels = vec![0u8; 4 * 4 * 4 - 1];
        let error = render_texture_read_rgba8(demesne, texture, &mut pixels)
            .expect_err("a wrong-size buffer must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Undestroyed children must not outlive their demesne. The allocator leak reports this provokes on stderr are expected.
    #[buckminster_test_support::test]
    fn demesne_teardown_releases_children() {
        let demesne = ready_demesne();
        let texture = ok(target(demesne, 4, 4), "texture create failed");
        let _encoder = ok(
            render_command_encoder_create(demesne),
            "encoder create failed",
        );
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
