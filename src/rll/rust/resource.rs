//! RLL resources: buffers, textures and their views, shader modules and render pipelines (bind groups, their layouts and samplers are binding.rs's), each created on the device from a descriptor and ended by Destroy, plus the native-only blocking texture readback goldens use.
//!
//! Storage is nested-in-parent: each demesne's RenderState (render.rs) owns one RidAllocator per child type, so a foreign demesne's handle fails the allocator-id check, and an undestroyed child is released with its demesne and reported by the allocator's leak report. Every export body runs under the demesne mutex (with_demesne), which serializes all access to that demesne's children. #[buckminster_object] generates the wrappers and exports around the entry methods.
//!
//! Error convention: every call runs inside the device's error scopes (render.rs's DeviceScope), so what WebGPU validates (sizes, usages, formats, shader source) fails the call that caused it with FfiCode::Validation, and the provider's own reasons are left to it rather than pre-checked here. Caller bugs WebGPU can't see (a never-initialized demesne, stale or foreign handles, a wrong-size readback buffer) are InvalidArgument; a provider failing what it promised (a readback map that never completes) is External.

use std::ffi::c_void;
use std::panic::catch_unwind;
use std::ptr;
use std::sync::Arc;

use buckminster_core::demesne::LOCK_DEMESNE;
use buckminster_core::ffi::{FfiCode, FfiError, buckminster_enum, buckminster_object};
use buckminster_core::lock::Mutex;
use buckminster_core::lock_class;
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

/// A block of GPU memory: vertices, indices, uniforms, or a copy source or destination.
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
    mip_level_count: u32,
    format: RenderTextureFormat,
    readback: ReadbackSlot,
    // Some for a surface's frame: the surface reads whether its frame is still alive through this token's weak half.
    _frame_token: Option<Arc<()>>,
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
    pub(crate) fn texel_format(&self) -> RenderTextureFormat {
        self.format
    }

    pub(crate) fn new(
        texture: wg::WGPUTexture,
        width: u32,
        height: u32,
        mip_level_count: u32,
        format: RenderTextureFormat,
    ) -> TextureEntry {
        TextureEntry::with_frame_token(texture, width, height, mip_level_count, format, None)
    }

    /// A surface's frame texture, holding the token its surface watches.
    pub(crate) fn new_frame(
        texture: wg::WGPUTexture,
        width: u32,
        height: u32,
        format: RenderTextureFormat,
        token: Arc<()>,
    ) -> TextureEntry {
        TextureEntry::with_frame_token(texture, width, height, 1, format, Some(token))
    }

    fn with_frame_token(
        texture: wg::WGPUTexture,
        width: u32,
        height: u32,
        mip_level_count: u32,
        format: RenderTextureFormat,
        frame_token: Option<Arc<()>>,
    ) -> TextureEntry {
        TextureEntry {
            texture,
            width,
            height,
            mip_level_count,
            format,
            readback: ReadbackSlot::new(&TEXTURE_READBACK),
            _frame_token: frame_token,
            #[cfg(test)]
            drop_probe: None,
        }
    }
}

/// A two-dimensional texture: a render target, a shader's sampled image, or a surface's current frame.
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
            mipLevelCount: descriptor.mip_level_count,
            sampleCount: 1,
            viewFormatCount: 0,
            viewFormats: ptr::null(),
        };
        let texture = unsafe { wg::wgpuDeviceCreateTexture(gpu.device, &raw) };
        Ok(TextureEntry::new(
            texture,
            descriptor.width,
            descriptor.height,
            descriptor.mip_level_count,
            descriptor.format,
        ))
    }

    /// The surface's texture to render this frame into, or null when there is no frame to render (the surface is parked at zero size, occluded, mid-resize, or lost with its window): skip the frame. Call Present once the frame's work is submitted, and Destroy the texture after (RenderFrame does both). Fails when the surface was never configured or already has a frame out. Destroying the texture before Present abandons the frame, an error the next call reports and recovers from.
    #[object(create(on = surface, name = get_current_texture, optional))]
    fn current(
        ctx: TextureCtx<'_>,
        surface: Rid<handle::Surface>,
    ) -> Result<Option<TextureEntry>, FfiError> {
        let entry = ctx.surfaces.try_get_mut(surface).map_err(|why| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "render_texture_current: invalid surface handle {:#x}: {why}",
                    surface.raw()
                ),
            )
        })?;
        entry.acquire(surface, ctx.device)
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

    /// How many mip levels it has.
    #[object(getter)]
    #[expect(unused_variables)]
    fn mip_level_count(&mut self, texture: Rid<handle::Texture>, ctx: TextureCtx<'_>) -> u32 {
        self.mip_level_count
    }

    /// The texel format, which views are made in. A surface's frame texture reports its surface's configured format, the sRGB sibling where the surface is configured with a unorm base plus that sibling as its view format (a browser canvas), where WebGPU would report the base.
    #[object(getter)]
    #[expect(unused_variables)]
    fn format(
        &mut self,
        texture: Rid<handle::Texture>,
        ctx: TextureCtx<'_>,
    ) -> RenderTextureFormat {
        self.format
    }

    /// Starts reading a texture's full-size level back (RGBA8, or a 32-bit integer format for integer targets; made with CopySrc usage): copies it into a mappable buffer and requests the map. RenderPump completes it; poll ReadbackStatus, then ReadbackTake. One readback per texture at a time. For goldens and tooling, never sim input; WebGPU has no counterpart (it maps buffers instead).
    #[object(internal)]
    #[expect(unused_variables)]
    fn readback_start(
        &mut self,
        texture: Rid<handle::Texture>,
        ctx: TextureCtx<'_>,
    ) -> Result<(), FfiError> {
        let gpu = ctx.device.live();
        self.readback.start(
            "render_texture_readback_start",
            gpu.device,
            gpu.queue,
            self.texture,
            self.width,
            self.height,
            self.format,
        )
    }

    /// Where this texture's readback stands. Fails when none was started.
    #[object(internal)]
    #[expect(unused_variables)]
    fn readback_status(
        &mut self,
        texture: Rid<handle::Texture>,
        ctx: TextureCtx<'_>,
    ) -> Result<RenderReadbackStatus, FfiError> {
        self.readback.status("render_texture_readback_status")
    }

    /// Takes a Ready readback's pixels, tightly packed, and ends the readback. Fails unless it is Ready; a Failed one is ended too, with the provider's reason.
    #[object(internal)]
    #[expect(unused_variables)]
    fn readback_take(
        &mut self,
        texture: Rid<handle::Texture>,
        ctx: TextureCtx<'_>,
        pixels: &mut [u8],
    ) -> Result<(), FfiError> {
        self.readback.take("render_texture_readback_take", pixels)
    }

    /// Destroys the texture, releasing it now rather than at demesne teardown. A surface frame is destroyed after Present; destroyed before, it abandons the frame, which is an error.
    #[object(destroy)]
    fn destroy(self) {}
}

pub(crate) struct TextureViewEntry {
    pub(crate) view: wg::WGPUTextureView,
    // The view's format, which decides the clear value a pass may give it.
    pub(crate) format: RenderTextureFormat,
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
    /// Creates a view of the whole texture, every mip level, in its format.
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
        // The texture's format as the RLL reports it, which for a web canvas frame configured with an sRGB format is the sRGB view of a linear canvas (surface.rs, srgb_sibling); everywhere else it is the texture's own.
        let descriptor = wg::WGPUTextureViewDescriptor {
            nextInChain: ptr::null_mut(),
            label: no_label(),
            format: found.format.to_wgpu(),
            dimension: wg::WGPUTextureViewDimension_WGPUTextureViewDimension_Undefined,
            baseMipLevel: 0,
            mipLevelCount: wg::WGPU_MIP_LEVEL_COUNT_UNDEFINED,
            baseArrayLayer: 0,
            arrayLayerCount: wg::WGPU_ARRAY_LAYER_COUNT_UNDEFINED,
            aspect: wg::WGPUTextureAspect_WGPUTextureAspect_All,
            usage: wg::WGPUTextureUsage_None,
        };
        let view = unsafe { wg::wgpuTextureCreateView(found.texture, &descriptor) };
        Ok(TextureViewEntry {
            view,
            format: found.format,
        })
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
                let blends: Vec<Option<wg::WGPUBlendState>> = fragment
                    .targets
                    .iter()
                    .map(|target| target.blend.map(blend_to_wgpu))
                    .collect();
                Some((module, fragment.entry_point, blends))
            }
        };
        // Built after the blends have their final home, since each target points into them.
        let targets: Vec<wg::WGPUColorTargetState> = match (&descriptor.fragment, &fragment_parts) {
            (Some(fragment), Some((_, _, blends))) => fragment
                .targets
                .iter()
                .zip(blends)
                .map(|(target, blend)| wg::WGPUColorTargetState {
                    nextInChain: ptr::null_mut(),
                    format: target.format.to_wgpu(),
                    blend: blend
                        .as_ref()
                        .map_or(ptr::null(), |blend| blend as *const wg::WGPUBlendState),
                    writeMask: wg::WGPUColorWriteMask_All,
                })
                .collect(),
            _ => Vec::new(),
        };
        let layout = match descriptor.layout {
            Some(rid) => resolve(ctx.pipeline_layouts, rid, CALL, "pipeline layout")?.layout,
            // Null is WebGPU's `auto`: the layout is derived from the shaders.
            None => ptr::null_mut(),
        };
        let depth_stencil = descriptor.depth_stencil.map(|depth| {
            // Stencil off: always pass, keep, and touch no bits.
            let stencil_off = wg::WGPUStencilFaceState {
                compare: wg::WGPUCompareFunction_WGPUCompareFunction_Always,
                failOp: wg::WGPUStencilOperation_WGPUStencilOperation_Keep,
                depthFailOp: wg::WGPUStencilOperation_WGPUStencilOperation_Keep,
                passOp: wg::WGPUStencilOperation_WGPUStencilOperation_Keep,
            };
            wg::WGPUDepthStencilState {
                nextInChain: ptr::null_mut(),
                format: depth.format.to_wgpu(),
                depthWriteEnabled: if depth.depth_write_enabled {
                    wg::WGPUOptionalBool_WGPUOptionalBool_True
                } else {
                    wg::WGPUOptionalBool_WGPUOptionalBool_False
                },
                depthCompare: depth.depth_compare.to_wgpu(),
                stencilFront: stencil_off,
                stencilBack: stencil_off,
                stencilReadMask: 0,
                stencilWriteMask: 0,
                depthBias: 0,
                depthBiasSlopeScale: 0.0,
                depthBiasClamp: 0.0,
            }
        });
        let fragment =
            fragment_parts
                .as_ref()
                .map(|(module, entry_point, _)| wg::WGPUFragmentState {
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
            layout,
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
            depthStencil: depth_stencil.as_ref().map_or(ptr::null(), |depth| {
                depth as *const wg::WGPUDepthStencilState
            }),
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

fn blend_to_wgpu(blend: crate::vocab::RenderBlendState<'_>) -> wg::WGPUBlendState {
    let component = |part: crate::vocab::RenderBlendComponent<'_>| wg::WGPUBlendComponent {
        operation: part.operation.to_wgpu(),
        srcFactor: part.src_factor.to_wgpu(),
        dstFactor: part.dst_factor.to_wgpu(),
    };
    wg::WGPUBlendState {
        color: component(blend.color),
        alpha: component(blend.alpha),
    }
}

/// Where a texture readback stands.
#[buckminster_enum]
#[repr(u32)]
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum RenderReadbackStatus {
    /// The map is in flight: keep pumping.
    Pending = 0,
    /// The pixels are ready to take.
    Ready = 1,
    /// The map failed; taking reports why.
    Failed = 2,
}

// A texture's one readback at a time, with the checks every reader makes: a format the copy can move as raw texels, no second start while one is in flight, a buffer of exactly the size the readback started with, and a take that ends it. A texture's readback and a surface's capture share it; `call` names the export in errors, and `names` the rest of what they say.
pub(crate) struct ReadbackSlot {
    names: &'static ReadbackNames,
    in_flight: Option<InFlight>,
}

// How a slot's errors name what it reads and its status call.
pub(crate) struct ReadbackNames {
    pub(crate) subject: &'static str,
    pub(crate) status: &'static str,
    pub(crate) none: &'static str,
}

pub(crate) const TEXTURE_READBACK: ReadbackNames = ReadbackNames {
    subject: "this texture",
    status: "ReadbackStatus",
    none: "no readback was started on this texture",
};

// A readback with the geometry it started with, which its take must match.
struct InFlight {
    readback: Readback,
    width: u32,
    height: u32,
    texel_bytes: u32,
}

impl ReadbackSlot {
    pub(crate) fn new(names: &'static ReadbackNames) -> ReadbackSlot {
        ReadbackSlot {
            names,
            in_flight: None,
        }
    }

    #[expect(clippy::too_many_arguments)]
    pub(crate) fn start(
        &mut self,
        call: &str,
        device: wg::WGPUDevice,
        queue: wg::WGPUQueue,
        texture: wg::WGPUTexture,
        width: u32,
        height: u32,
        format: RenderTextureFormat,
    ) -> Result<(), FfiError> {
        // The copy moves raw texels, taken tightly packed, so a format outside these could come back as wrong bytes rather than an error.
        if !matches!(
            format,
            RenderTextureFormat::Rgba8Unorm
                | RenderTextureFormat::Rgba8UnormSrgb
                | RenderTextureFormat::R32Uint
                | RenderTextureFormat::R32Sint
                | RenderTextureFormat::Rg32Uint
                | RenderTextureFormat::Rg32Sint
                | RenderTextureFormat::Rgba32Uint
                | RenderTextureFormat::Rgba32Sint
        ) {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{call}: the texture is {format:?}; readback takes Rgba8Unorm, Rgba8UnormSrgb or a 32-bit integer format"
                ),
            ));
        }
        if self.in_flight.is_some() {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{call}: a readback is already in flight on {}; take it first",
                    self.names.subject
                ),
            ));
        }
        // Every format readback accepts is uncompressed, so it has a texel size.
        let texel_bytes = format
            .texel_bytes()
            .expect("readback refuses formats without a texel size");
        self.in_flight = Some(InFlight {
            readback: Readback::start(device, queue, texture, width, height, texel_bytes),
            width,
            height,
            texel_bytes,
        });
        Ok(())
    }

    pub(crate) fn status(&self, call: &str) -> Result<RenderReadbackStatus, FfiError> {
        Ok(self.started(call)?.readback.status())
    }

    // The width and height of the readback in flight, which a take's buffer must hold.
    pub(crate) fn size(&self, call: &str) -> Result<(u32, u32), FfiError> {
        let in_flight = self.started(call)?;
        Ok((in_flight.width, in_flight.height))
    }

    pub(crate) fn take(&mut self, call: &str, pixels: &mut [u8]) -> Result<(), FfiError> {
        let in_flight = self.started(call)?;
        let expected =
            in_flight.width as usize * in_flight.height as usize * in_flight.texel_bytes as usize;
        if pixels.len() != expected {
            return Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{call}: buffer holds {} bytes but the {}x{} texture needs exactly {expected}",
                    pixels.len(),
                    in_flight.width,
                    in_flight.height
                ),
            ));
        }
        match in_flight.readback.status() {
            RenderReadbackStatus::Pending => Err(FfiError::new(
                FfiCode::InvalidArgument,
                format!(
                    "{call}: the readback is still pending; pump until {} reports Ready",
                    self.names.status
                ),
            )),
            RenderReadbackStatus::Failed => {
                let message = in_flight.readback.failure();
                self.in_flight = None;
                Err(FfiError::new(
                    FfiCode::External,
                    format!("{call}: the buffer map failed: {message}"),
                ))
            }
            RenderReadbackStatus::Ready => {
                let result = in_flight.readback.copy_out(
                    in_flight.width,
                    in_flight.height,
                    in_flight.texel_bytes,
                    pixels,
                );
                self.in_flight = None;
                result
            }
        }
    }

    fn started(&self, call: &str) -> Result<&InFlight, FfiError> {
        self.in_flight.as_ref().ok_or_else(|| {
            FfiError::new(
                FfiCode::InvalidArgument,
                format!("{call}: {}", self.names.none),
            )
        })
    }
}

// The readback's map slot, written by the map callback, which fires inside wgpuInstanceProcessEvents under the pumping demesne's lock.
lock_class! { LOCK_RLL_MAP_DONE: under [LOCK_DEMESNE] }

// A texture's readback in flight: the copy is submitted and the staging buffer's map requested; ProcessEvents (RenderPump) delivers the map into `slot`. Nothing waits on the GPU, which is what lets the browser run it.
pub(crate) struct Readback {
    buffer: wg::WGPUBuffer,
    bytes_per_row: u32,
    slot: Arc<Mutex<MapDone>>,
}

impl Drop for Readback {
    fn drop(&mut self) {
        // Releasing a mapped or still-mapping buffer is fine: release implies unmap, and a pending map completes as aborted into the slot the callback still holds.
        unsafe { wg::wgpuBufferRelease(self.buffer) };
    }
}

impl Readback {
    // Copy into a mappable staging buffer with 256-aligned rows, submit, and request the map.
    pub(crate) fn start(
        device: wg::WGPUDevice,
        queue: wg::WGPUQueue,
        raw_texture: wg::WGPUTexture,
        width: u32,
        height: u32,
        texel_bytes: u32,
    ) -> Readback {
        let bytes_per_row = (width * texel_bytes).div_ceil(256) * 256;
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
        let slot: Arc<Mutex<MapDone>> =
            Arc::new(Mutex::new(&LOCK_RLL_MAP_DONE, MapDone::default()));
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
        Readback {
            buffer,
            bytes_per_row,
            slot,
        }
    }

    pub(crate) fn status(&self) -> RenderReadbackStatus {
        match &self.slot.lock().expect(MAP_SLOT_POISON).result {
            None => RenderReadbackStatus::Pending,
            Some((status, _)) if *status == wg::WGPUMapAsyncStatus_WGPUMapAsyncStatus_Success => {
                RenderReadbackStatus::Ready
            }
            Some(_) => RenderReadbackStatus::Failed,
        }
    }

    // Error or Aborted on the engine's own request usually follows a rejected copy (a texture without CopySrc usage), which the start call's error scope reported as Validation.
    pub(crate) fn failure(&self) -> String {
        match &self.slot.lock().expect(MAP_SLOT_POISON).result {
            Some((status, message)) => format!("status {status}: {message}"),
            None => String::from("(still pending)"),
        }
    }

    // Repacks the 256-aligned rows tightly.
    pub(crate) fn copy_out(
        &self,
        width: u32,
        height: u32,
        texel_bytes: u32,
        pixels: &mut [u8],
    ) -> Result<(), FfiError> {
        let size = self.bytes_per_row as usize * height as usize;
        // Not wgpuBufferReadMappedRange (the header's wasm-preferred accessor): wgpu-native v29 panics todo!() on it inside a C frame, an instant abort. Revisit when the pin moves.
        let mapped = unsafe { wg::wgpuBufferGetConstMappedRange(self.buffer, 0, size) };
        if mapped.is_null() {
            return Err(FfiError::new(
                FfiCode::External,
                "render_texture_readback_take: the mapped range came back null despite a successful map",
            ));
        }
        let row_bytes = (width * texel_bytes) as usize;
        for row in 0..height as usize {
            unsafe {
                std::ptr::copy_nonoverlapping(
                    mapped.cast::<u8>().add(row * self.bytes_per_row as usize),
                    pixels[row * row_bytes..].as_mut_ptr(),
                    row_bytes,
                );
            }
        }
        unsafe { wg::wgpuBufferUnmap(self.buffer) };
        Ok(())
    }
}

const MAP_SLOT_POISON: &str = "readback map slot poisoned: a panic escaped the map callback";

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
        slot.lock().expect(MAP_SLOT_POISON).result = Some((status, message));
    });
    if outcome.is_err() {
        eprintln!(
            "[buckminster:render] panic inside the buffer-map callback; the readback in progress is suspect"
        );
    }
}

// Native-only like the rest of the crate's Rust tests; needs a WebGPU adapter (test, test-all and coverage offer them the software Vulkan driver provisioning resolves, for machines with no GPU, tools/lib/softvulkan.py).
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
        render_command_buffer_finish, render_command_encoder_create,
        render_command_encoder_destroy, render_pass_encoder_begin, render_pass_encoder_draw,
        render_pass_encoder_end, render_queue_submit,
    };
    use crate::render::{RenderInitStatus, render_init_start, render_pump};
    use crate::vocab::{
        RenderLoadOp, RenderPassColorAttachment, RenderPassDepthStencilAttachment,
        RenderPassDescriptor, RenderStoreOp, RenderTextureUsage,
    };
    use buckminster_general::Color;
    use buckminster_general::vector::{Vector4I, Vector4U};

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
                mip_level_count: 1,
                format: RenderTextureFormat::Rgba8Unorm,
                usage: Flags::from(RenderTextureUsage::RenderAttachment)
                    | RenderTextureUsage::CopySrc,
                lifetime: PhantomData,
            },
        )
    }

    // Readback completes through the pump, as it must in the browser; the bound turns a lost completion into a failure instead of a spin.
    fn pump_until_settled(demesne: Rid<core_handle::Demesne>, texture: Rid<handle::Texture>) {
        let started = std::time::Instant::now();
        while ok(
            render_texture_readback_status(demesne, texture),
            "status failed",
        ) == RenderReadbackStatus::Pending
        {
            assert!(
                started.elapsed() < std::time::Duration::from_secs(30),
                "the readback never completed"
            );
            ok(crate::render::render_pump(demesne), "pump failed");
        }
    }

    fn read_back(
        demesne: Rid<core_handle::Demesne>,
        texture: Rid<handle::Texture>,
        width: usize,
        height: usize,
    ) -> Vec<u8> {
        read_back_texels(demesne, texture, width, height, 4)
    }

    fn read_back_texels(
        demesne: Rid<core_handle::Demesne>,
        texture: Rid<handle::Texture>,
        width: usize,
        height: usize,
        texel_bytes: usize,
    ) -> Vec<u8> {
        ok(
            render_texture_readback_start(demesne, texture),
            "readback start failed",
        );
        pump_until_settled(demesne, texture);
        let mut pixels = vec![0u8; width * height * texel_bytes];
        ok(
            render_texture_readback_take(demesne, texture, &mut pixels),
            "readback take failed",
        );
        pixels
    }

    // A color attachment cleared to a float color.
    fn cleared(view: Rid<handle::TextureView>, color: Color) -> RenderPassColorAttachment<'static> {
        RenderPassColorAttachment {
            view,
            load_op: RenderLoadOp::Clear,
            store_op: RenderStoreOp::Store,
            clear_value: Some(color),
            clear_value_uint: None,
            clear_value_sint: None,
            lifetime: PhantomData,
        }
    }

    // A clear-only pass, end to end through the public API, checking the actual pixels.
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
        let attachments = [cleared(
            view,
            Color {
                r: 0.5,
                g: 0.25,
                b: 1.0,
                a: 1.0,
            },
        )];
        let pass = ok(
            render_pass_encoder_begin(
                demesne,
                encoder,
                RenderPassDescriptor {
                    color_attachments: DescList::slice(&attachments),
                    depth_stencil_attachment: None,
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
        let pixels = read_back(demesne, texture, 7, 5);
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
        let attachments = [cleared(
            view,
            Color {
                r: 0.0,
                g: 0.0,
                b: 0.0,
                a: 1.0,
            },
        )];
        let pass = ok(
            render_pass_encoder_begin(
                demesne,
                encoder,
                RenderPassDescriptor {
                    color_attachments: DescList::slice(&attachments),
                    depth_stencil_attachment: None,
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
                    mip_level_count: 1,
                    format: RenderTextureFormat::Bgra8Unorm,
                    usage: Flags::from(RenderTextureUsage::RenderAttachment)
                        | RenderTextureUsage::CopySrc,
                    lifetime: PhantomData,
                },
            ),
            "texture create failed",
        );
        let error = render_texture_readback_start(demesne, texture)
            .expect_err("a BGRA texture must be refused");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        destroy_targets(demesne, &[], &[texture]);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    fn attachment(
        view: Rid<handle::TextureView>,
        load_op: RenderLoadOp,
        clear_value: Option<Color>,
        clear_value_uint: Option<Vector4U>,
        clear_value_sint: Option<Vector4I>,
    ) -> RenderPassColorAttachment<'static> {
        RenderPassColorAttachment {
            view,
            load_op,
            store_op: RenderStoreOp::Store,
            clear_value,
            clear_value_uint,
            clear_value_sint,
            lifetime: PhantomData,
        }
    }

    fn destroy_targets(
        demesne: Rid<core_handle::Demesne>,
        views: &[Rid<handle::TextureView>],
        textures: &[Rid<handle::Texture>],
    ) {
        for view in views {
            ok(
                render_texture_view_destroy(demesne, *view),
                "view destroy failed",
            );
        }
        for texture in textures {
            ok(
                render_texture_destroy(demesne, *texture),
                "texture destroy failed",
            );
        }
    }

    fn texture_of(
        demesne: Rid<core_handle::Demesne>,
        format: RenderTextureFormat,
        width: u32,
        height: u32,
    ) -> Rid<handle::Texture> {
        ok(
            render_texture_create(
                demesne,
                RenderTextureDescriptor {
                    width,
                    height,
                    mip_level_count: 1,
                    format,
                    usage: Flags::from(RenderTextureUsage::RenderAttachment)
                        | RenderTextureUsage::CopySrc,
                    lifetime: PhantomData,
                },
            ),
            "texture create failed",
        )
    }

    // Clears a 3x2 integer target through `attachment` (given its view) and reads its texels back as each channel's 32 bits; `clear_draw` arms or disarms the clear-draw workaround whatever the provider, and None leaves it as init's clear probe decided.
    fn clear_and_read(
        format: RenderTextureFormat,
        clear_draw: Option<bool>,
        attachment: impl Fn(Rid<handle::TextureView>) -> RenderPassColorAttachment<'static>,
    ) -> Vec<u32> {
        let demesne = ready_demesne();
        if let Some(armed) = clear_draw {
            crate::render::set_clear_draw(demesne, armed);
        }
        let texture = texture_of(demesne, format, 3, 2);
        let view = ok(
            render_texture_view_create(demesne, texture),
            "view create failed",
        );
        let encoder = ok(
            render_command_encoder_create(demesne),
            "encoder create failed",
        );
        let attachments = [attachment(view)];
        let pass = ok(
            render_pass_encoder_begin(
                demesne,
                encoder,
                RenderPassDescriptor {
                    color_attachments: DescList::slice(&attachments),
                    depth_stencil_attachment: None,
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
        let texel_bytes = format.texel_bytes().expect("an integer format") as usize;
        let pixels = read_back_texels(demesne, texture, 3, 2, texel_bytes);
        destroy_targets(demesne, &[view], &[texture]);
        ok(demesne_destroy(demesne), "demesne destroy failed");
        pixels
            .chunks_exact(4)
            .map(|bits| u32::from_le_bytes(bits.try_into().expect("4 bytes")))
            .collect()
    }

    fn uint_clear(
        view: Rid<handle::TextureView>,
        value: Vector4U,
    ) -> RenderPassColorAttachment<'static> {
        attachment(view, RenderLoadOp::Clear, None, Some(value), None)
    }

    fn sint_clear(
        view: Rid<handle::TextureView>,
        value: Vector4I,
    ) -> RenderPassColorAttachment<'static> {
        attachment(view, RenderLoadOp::Clear, None, None, Some(value))
    }

    fn uint_x(x: u32) -> Vector4U {
        Vector4U {
            x,
            y: 0,
            z: 0,
            w: 0,
        }
    }

    // Each texel's channels, given the format's channel count.
    fn texels(bits: &[u32], channels: usize) -> Vec<Vec<u32>> {
        bits.chunks_exact(channels).map(<[u32]>::to_vec).collect()
    }

    // Integer targets clear through the integer clear values, exactly: 2^24 + 1 and -(2^24 + 1) are the first integers f32 can't hold, so a path through f32 would land on a neighbour, and 2^32 - 256 and i32::MIN are the largest magnitudes f32 holds, which the workaround leaves to the provider. Each runs as init's clear probe decided (drawn on D3D12) and again drawn whatever the backend; every channel holds a different value, so a draw writing the wrong channel shows.
    #[buckminster_test_support::test]
    fn integer_clears_are_exact() {
        for clear_draw in [None, Some(true)] {
            for value in [16_777_217, u32::MAX, 4_294_967_040] {
                let bits = clear_and_read(RenderTextureFormat::R32Uint, clear_draw, |view| {
                    uint_clear(view, uint_x(value))
                });
                assert_eq!(bits, [value; 6], "clear_draw: {clear_draw:?}");
            }
            for value in [-16_777_217, i32::MIN] {
                let bits = clear_and_read(RenderTextureFormat::R32Sint, clear_draw, |view| {
                    sint_clear(
                        view,
                        Vector4I {
                            x: value,
                            y: 0,
                            z: 0,
                            w: 0,
                        },
                    )
                });
                assert_eq!(bits, [value as u32; 6], "clear_draw: {clear_draw:?}");
            }
            let rg = Vector4U {
                x: 7,
                y: 16_777_219,
                z: 0,
                w: 0,
            };
            let bits = clear_and_read(RenderTextureFormat::Rg32Uint, clear_draw, |view| {
                uint_clear(view, rg)
            });
            assert_eq!(
                texels(&bits, 2),
                vec![vec![7, 16_777_219]; 6],
                "clear_draw: {clear_draw:?}"
            );
            let rgba = Vector4U {
                x: 16_777_217,
                y: 3,
                z: u32::MAX,
                w: 16_777_221,
            };
            let bits = clear_and_read(RenderTextureFormat::Rgba32Uint, clear_draw, |view| {
                uint_clear(view, rgba)
            });
            assert_eq!(
                texels(&bits, 4),
                vec![vec![16_777_217, 3, u32::MAX, 16_777_221]; 6],
                "clear_draw: {clear_draw:?}"
            );
            let rgba = Vector4I {
                x: -5,
                y: -16_777_217,
                z: i32::MAX,
                w: 16_777_219,
            };
            let bits = clear_and_read(RenderTextureFormat::Rgba32Sint, clear_draw, |view| {
                sint_clear(view, rgba)
            });
            let expected: Vec<u32> = [-5, -16_777_217, i32::MAX, 16_777_219]
                .map(|value: i32| value as u32)
                .to_vec();
            assert_eq!(
                texels(&bits, 4),
                vec![expected; 6],
                "clear_draw: {clear_draw:?}"
            );
        }
    }

    // Watches for the upstream fix (WAITING.md "wgpu D3D12: integer clears go through f32"): on D3D12 the probe must still find the provider's own clear inexact, and wherever it armed the workaround, a clear without it is indeed inexact. Once a wgpu-native bump fixes D3D12, this fails, and the workaround can go. On Vulkan, which clears exactly, the probe must not arm it.
    #[buckminster_test_support::test]
    fn integer_clears_are_still_inexact_where_the_probe_armed_the_workaround() {
        let demesne = ready_demesne();
        let backend = crate::render::backend_type(demesne);
        let armed = crate::render::set_clear_draw(demesne, false);
        ok(demesne_destroy(demesne), "demesne destroy failed");
        if backend == wg::WGPUBackendType_WGPUBackendType_D3D12 {
            assert!(
                armed,
                "the clear probe found D3D12 clearing integers exactly: wgpu fixed it, so retire the workaround (WAITING.md)"
            );
        }
        if backend == wg::WGPUBackendType_WGPUBackendType_Vulkan {
            assert!(
                !armed,
                "the clear probe armed the workaround on Vulkan, which clears integers exactly"
            );
        }
        if !armed {
            return;
        }
        let bits = clear_and_read(RenderTextureFormat::R32Uint, Some(false), |view| {
            uint_clear(view, uint_x(16_777_217))
        });
        assert_ne!(
            bits, [16_777_217; 6],
            "the probe armed the workaround, but the provider's own clear is exact"
        );
    }

    // A drawn clear leaves the rest of the pass as the caller described it: the float attachment beside it clears as asked, and a depth attachment rides along.
    #[buckminster_test_support::test]
    fn clear_draws_leave_the_rest_of_the_pass_alone() {
        let demesne = ready_demesne();
        crate::render::set_clear_draw(demesne, true);
        let uint_texture = texture_of(demesne, RenderTextureFormat::R32Uint, 3, 2);
        let float_texture = texture_of(demesne, RenderTextureFormat::Rgba8Unorm, 3, 2);
        let depth_texture = texture_of(demesne, RenderTextureFormat::Depth32Float, 3, 2);
        let uint_view = ok(
            render_texture_view_create(demesne, uint_texture),
            "view create failed",
        );
        let float_view = ok(
            render_texture_view_create(demesne, float_texture),
            "view create failed",
        );
        let depth_view = ok(
            render_texture_view_create(demesne, depth_texture),
            "view create failed",
        );
        let encoder = ok(
            render_command_encoder_create(demesne),
            "encoder create failed",
        );
        let attachments = [
            uint_clear(uint_view, uint_x(16_777_217)),
            cleared(
                float_view,
                Color {
                    r: 1.0,
                    g: 0.0,
                    b: 0.0,
                    a: 1.0,
                },
            ),
        ];
        let pass = ok(
            render_pass_encoder_begin(
                demesne,
                encoder,
                RenderPassDescriptor {
                    color_attachments: DescList::slice(&attachments),
                    depth_stencil_attachment: Some(RenderPassDepthStencilAttachment {
                        view: depth_view,
                        depth_load_op: RenderLoadOp::Clear,
                        depth_store_op: RenderStoreOp::Store,
                        depth_clear_value: 0.5,
                        lifetime: PhantomData,
                    }),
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
        assert_eq!(
            read_back(demesne, uint_texture, 3, 2),
            16_777_217u32.to_le_bytes().repeat(6)
        );
        assert_eq!(
            read_back(demesne, float_texture, 3, 2),
            [255, 0, 0, 255].repeat(6)
        );
        destroy_targets(
            demesne,
            &[uint_view, float_view, depth_view],
            &[uint_texture, float_texture, depth_texture],
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // The drawn clear runs in a pass of its own, so the caller's pass starts with no pipeline bound: a draw before set_pipeline is still refused.
    #[buckminster_test_support::test]
    fn clear_draws_leave_no_pipeline_bound() {
        let demesne = ready_demesne();
        crate::render::set_clear_draw(demesne, true);
        let texture = texture_of(demesne, RenderTextureFormat::R32Uint, 3, 2);
        let view = ok(
            render_texture_view_create(demesne, texture),
            "view create failed",
        );
        let encoder = ok(
            render_command_encoder_create(demesne),
            "encoder create failed",
        );
        let attachments = [uint_clear(view, uint_x(16_777_217))];
        let pass = ok(
            render_pass_encoder_begin(
                demesne,
                encoder,
                RenderPassDescriptor {
                    color_attachments: DescList::slice(&attachments),
                    depth_stencil_attachment: None,
                },
            ),
            "begin failed",
        );
        ok(
            render_pass_encoder_draw(demesne, pass, 3, 1, 0, 0),
            "draw failed",
        );
        ok(render_pass_encoder_end(demesne, pass), "end failed");
        let error = render_command_buffer_finish(demesne, encoder)
            .expect_err("a draw with no pipeline must fail the encoder");
        assert_eq!(error.code, FfiCode::Validation);
        destroy_targets(demesne, &[view], &[texture]);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // A begin refused for a later colour attachment, or for its depth attachment, records nothing for an earlier attachment's drawn clear: the target keeps its zeroed contents.
    #[buckminster_test_support::test]
    fn refused_begins_record_no_clear_draw() {
        let demesne = ready_demesne();
        crate::render::set_clear_draw(demesne, true);
        let uint_texture = texture_of(demesne, RenderTextureFormat::R32Uint, 3, 2);
        let uint_view = ok(
            render_texture_view_create(demesne, uint_texture),
            "view create failed",
        );
        let float_texture = texture_of(demesne, RenderTextureFormat::Rgba8Unorm, 3, 2);
        let float_view = ok(
            render_texture_view_create(demesne, float_texture),
            "view create failed",
        );
        let stale_texture = texture_of(demesne, RenderTextureFormat::Depth32Float, 3, 2);
        let stale_view = ok(
            render_texture_view_create(demesne, stale_texture),
            "view create failed",
        );
        ok(
            render_texture_view_destroy(demesne, stale_view),
            "view destroy failed",
        );
        let encoder = ok(
            render_command_encoder_create(demesne),
            "encoder create failed",
        );
        let later_colour_refused = [
            uint_clear(uint_view, uint_x(16_777_217)),
            uint_clear(float_view, uint_x(1)),
        ];
        let only_uint = [uint_clear(uint_view, uint_x(16_777_217))];
        let refusals = [
            RenderPassDescriptor {
                color_attachments: DescList::slice(&later_colour_refused),
                depth_stencil_attachment: None,
            },
            RenderPassDescriptor {
                color_attachments: DescList::slice(&only_uint),
                depth_stencil_attachment: Some(RenderPassDepthStencilAttachment {
                    view: stale_view,
                    depth_load_op: RenderLoadOp::Clear,
                    depth_store_op: RenderStoreOp::Store,
                    depth_clear_value: 1.0,
                    lifetime: PhantomData,
                }),
            },
        ];
        for descriptor in refusals {
            let error = render_pass_encoder_begin(demesne, encoder, descriptor)
                .expect_err("the begin must be refused");
            assert_eq!(error.code, FfiCode::InvalidArgument);
        }
        let commands = ok(
            render_command_buffer_finish(demesne, encoder),
            "finish failed",
        );
        ok(render_queue_submit(demesne, &[commands]), "submit failed");
        assert_eq!(read_back(demesne, uint_texture, 3, 2), [0; 24]);
        destroy_targets(
            demesne,
            &[uint_view, float_view],
            &[uint_texture, float_texture, stale_texture],
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Each clear the target couldn't use is refused, naming the attachment, rather than ignored or misread.
    #[buckminster_test_support::test]
    fn clears_the_target_cant_use_are_refused() {
        let demesne = ready_demesne();
        let float_texture = texture_of(demesne, RenderTextureFormat::Rgba8Unorm, 2, 2);
        let float_view = ok(
            render_texture_view_create(demesne, float_texture),
            "view create failed",
        );
        let uint_texture = texture_of(demesne, RenderTextureFormat::R32Uint, 2, 2);
        let uint_view = ok(
            render_texture_view_create(demesne, uint_texture),
            "view create failed",
        );
        let black = Color {
            r: 0.0,
            g: 0.0,
            b: 0.0,
            a: 1.0,
        };
        let ones = Vector4U {
            x: 1,
            y: 1,
            z: 1,
            w: 1,
        };
        let cases = [
            (
                "a Clear with no clear value",
                attachment(float_view, RenderLoadOp::Clear, None, None, None),
                "a Clear load needs clear_value",
            ),
            (
                "an integer clear on a float target",
                attachment(float_view, RenderLoadOp::Clear, None, Some(ones), None),
                "clear_value_uint given, but the target's format takes clear_value",
            ),
            (
                "a color clear on an integer target",
                attachment(uint_view, RenderLoadOp::Clear, Some(black), None, None),
                "clear_value given, but the target's format takes clear_value_uint",
            ),
            (
                "a clear with a Load",
                attachment(float_view, RenderLoadOp::Load, Some(black), None, None),
                "clear_value given with a Load, which clears nothing",
            ),
        ];
        for (label, case, expected) in cases {
            let encoder = ok(
                render_command_encoder_create(demesne),
                "encoder create failed",
            );
            let attachments = [case];
            let error = render_pass_encoder_begin(
                demesne,
                encoder,
                RenderPassDescriptor {
                    color_attachments: DescList::slice(&attachments),
                    depth_stencil_attachment: None,
                },
            )
            .expect_err(label);
            assert_eq!(error.code, FfiCode::InvalidArgument, "{label}");
            assert!(
                error.message.contains("color_attachments[0]") && error.message.contains(expected),
                "{label}: {}",
                error.message
            );
            ok(
                render_command_encoder_destroy(demesne, encoder),
                "encoder destroy failed",
            );
        }
        destroy_targets(
            demesne,
            &[float_view, uint_view],
            &[float_texture, uint_texture],
        );
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    #[buckminster_test_support::test]
    fn wrong_size_readback_buffer_is_invalid_argument() {
        let demesne = ready_demesne();
        let texture = ok(target(demesne, 4, 4), "texture create failed");
        ok(
            render_texture_readback_start(demesne, texture),
            "start failed",
        );
        pump_until_settled(demesne, texture);
        let mut pixels = vec![0u8; 4 * 4 * 4 - 1];
        let error = render_texture_readback_take(demesne, texture, &mut pixels)
            .expect_err("a wrong-size buffer must be rejected");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        destroy_targets(demesne, &[], &[texture]);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Two-phase: take refuses until the map completes, and consumes the readback when it does.
    #[buckminster_test_support::test]
    fn readback_take_refuses_while_pending_and_consumes_when_ready() {
        let demesne = ready_demesne();
        let texture = ok(target(demesne, 4, 4), "texture create failed");
        let error =
            render_texture_readback_status(demesne, texture).expect_err("no readback was started");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        ok(
            render_texture_readback_start(demesne, texture),
            "start failed",
        );
        let mut pixels = vec![0u8; 4 * 4 * 4];
        // No pump yet, so the map can't have been delivered.
        assert_eq!(
            ok(
                render_texture_readback_status(demesne, texture),
                "status failed"
            ),
            RenderReadbackStatus::Pending
        );
        let error = render_texture_readback_take(demesne, texture, &mut pixels)
            .expect_err("a pending readback can't be taken");
        assert_eq!(error.code, FfiCode::InvalidArgument);
        let again = render_texture_readback_start(demesne, texture)
            .expect_err("one readback per texture at a time");
        assert_eq!(again.code, FfiCode::InvalidArgument);
        pump_until_settled(demesne, texture);
        ok(
            render_texture_readback_take(demesne, texture, &mut pixels),
            "take failed",
        );
        render_texture_readback_status(demesne, texture).expect_err("take ended the readback");
        destroy_targets(demesne, &[], &[texture]);
        ok(demesne_destroy(demesne), "demesne destroy failed");
    }

    // Undestroyed children must not outlive their demesne, whose one report names each kind left.
    #[buckminster_test_support::test]
    fn demesne_teardown_releases_children() {
        log.expect(log::Level::Warn, |record| {
            record.message.contains("1 rll::command_encoders")
                && record.message.contains("1 rll::textures")
        });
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
