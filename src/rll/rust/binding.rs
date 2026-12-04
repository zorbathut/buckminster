//! What shaders read besides vertices: bind group layouts, pipeline layouts built from them, bind groups of buffers, samplers and texture views, and the samplers themselves. Each entry lives in its demesne's RenderState registry and is released by its Drop (null-guarded, as every RLL entry's is); every create runs under the device's error scopes, so what WebGPU validates fails the call that caused it. resource.rs's header has the conventions in full.

use std::ptr;

use buckminster_core::ffi::{FfiError, buckminster_object};
use buckminster_webgpu_sys::webgpu as wg;

use crate::render::RenderDevice;
use crate::render::{BindGroupCtx, DeviceCtx, PipelineLayoutCtx, resolve};
use crate::vocab::{
    RenderBindGroupDescriptor, RenderBindGroupLayoutDescriptor, RenderPipelineLayoutDescriptor,
    RenderSamplerDescriptor, no_label, shader_stage_to_wgpu,
};

pub(crate) struct BindGroupLayoutEntry {
    pub(crate) layout: wg::WGPUBindGroupLayout,
}
// Raw wgpu handles; same justification as RenderCore.
unsafe impl Send for BindGroupLayoutEntry {}

impl Drop for BindGroupLayoutEntry {
    fn drop(&mut self) {
        if !self.layout.is_null() {
            unsafe { wg::wgpuBindGroupLayoutRelease(self.layout) };
        }
    }
}

/// The shape of one bind group: which bindings it has, what each binds, and which stages see it.
#[buckminster_object(prefix = render_bind_group_layout, marker = crate::handle::BindGroupLayout, access = crate::render::bind_group_layout_children, scope = crate::render::DeviceScope, cs_class)]
impl BindGroupLayoutEntry {
    /// Creates a bind group layout.
    #[object(create(on = RenderDevice, name = create_bind_group_layout))]
    fn create(
        ctx: DeviceCtx,
        descriptor: RenderBindGroupLayoutDescriptor<'_>,
    ) -> Result<BindGroupLayoutEntry, FfiError> {
        let gpu = ctx.ready("render_bind_group_layout_create")?;
        // An absent kind is webgpu.h's zeroed BindingNotUsed; WebGPU refuses an entry with none or several.
        let entries: Vec<wg::WGPUBindGroupLayoutEntry> = descriptor
            .entries
            .iter()
            .map(|entry| wg::WGPUBindGroupLayoutEntry {
                nextInChain: ptr::null_mut(),
                binding: entry.binding,
                visibility: shader_stage_to_wgpu(entry.visibility),
                bindingArraySize: 0,
                buffer: wg::WGPUBufferBindingLayout {
                    nextInChain: ptr::null_mut(),
                    type_: entry.buffer.map_or(
                        wg::WGPUBufferBindingType_WGPUBufferBindingType_BindingNotUsed,
                        |buffer| buffer.r#type.to_wgpu(),
                    ),
                    hasDynamicOffset: entry
                        .buffer
                        .is_some_and(|buffer| buffer.has_dynamic_offset)
                        .into(),
                    minBindingSize: entry.buffer.map_or(0, |buffer| buffer.min_binding_size),
                },
                sampler: wg::WGPUSamplerBindingLayout {
                    nextInChain: ptr::null_mut(),
                    type_: entry.sampler.map_or(
                        wg::WGPUSamplerBindingType_WGPUSamplerBindingType_BindingNotUsed,
                        |sampler| sampler.r#type.to_wgpu(),
                    ),
                },
                texture: wg::WGPUTextureBindingLayout {
                    nextInChain: ptr::null_mut(),
                    sampleType: entry.texture.map_or(
                        wg::WGPUTextureSampleType_WGPUTextureSampleType_BindingNotUsed,
                        |texture| texture.sample_type.to_wgpu(),
                    ),
                    viewDimension: if entry.texture.is_some() {
                        wg::WGPUTextureViewDimension_WGPUTextureViewDimension_2D
                    } else {
                        wg::WGPUTextureViewDimension_WGPUTextureViewDimension_Undefined
                    },
                    multisampled: 0,
                },
                storageTexture: wg::WGPUStorageTextureBindingLayout {
                    nextInChain: ptr::null_mut(),
                    access: wg::WGPUStorageTextureAccess_WGPUStorageTextureAccess_BindingNotUsed,
                    format: wg::WGPUTextureFormat_WGPUTextureFormat_Undefined,
                    viewDimension: wg::WGPUTextureViewDimension_WGPUTextureViewDimension_Undefined,
                },
            })
            .collect();
        let raw = wg::WGPUBindGroupLayoutDescriptor {
            nextInChain: ptr::null_mut(),
            label: no_label(),
            entryCount: entries.len(),
            entries: entries.as_ptr(),
        };
        let layout = unsafe { wg::wgpuDeviceCreateBindGroupLayout(gpu.device, &raw) };
        Ok(BindGroupLayoutEntry { layout })
    }

    /// Destroys the layout, releasing it now rather than at demesne teardown; pipeline layouts and bind groups made from it keep working.
    #[object(destroy)]
    fn destroy(self) {}
}

pub(crate) struct PipelineLayoutEntry {
    pub(crate) layout: wg::WGPUPipelineLayout,
}
unsafe impl Send for PipelineLayoutEntry {}

impl Drop for PipelineLayoutEntry {
    fn drop(&mut self) {
        if !self.layout.is_null() {
            unsafe { wg::wgpuPipelineLayoutRelease(self.layout) };
        }
    }
}

/// The bind group layouts a pipeline takes, one per group index.
#[buckminster_object(prefix = render_pipeline_layout, marker = crate::handle::PipelineLayout, access = crate::render::pipeline_layout_children, scope = crate::render::DeviceScope, cs_class)]
impl PipelineLayoutEntry {
    /// Creates a pipeline layout.
    #[object(create(on = RenderDevice, name = create_pipeline_layout))]
    fn create(
        ctx: PipelineLayoutCtx<'_>,
        descriptor: RenderPipelineLayoutDescriptor<'_>,
    ) -> Result<PipelineLayoutEntry, FfiError> {
        const CALL: &str = "render_pipeline_layout_create";
        let gpu = ctx.device.ready(CALL)?;
        let layouts = descriptor
            .bind_group_layouts
            .iter()
            .map(|layout| {
                Ok(resolve(ctx.bind_group_layouts, layout, CALL, "bind group layout")?.layout)
            })
            .collect::<Result<Vec<_>, FfiError>>()?;
        let raw = wg::WGPUPipelineLayoutDescriptor {
            nextInChain: ptr::null_mut(),
            label: no_label(),
            bindGroupLayoutCount: layouts.len(),
            bindGroupLayouts: layouts.as_ptr(),
            immediateSize: 0,
        };
        let layout = unsafe { wg::wgpuDeviceCreatePipelineLayout(gpu.device, &raw) };
        Ok(PipelineLayoutEntry { layout })
    }

    /// Destroys the layout, releasing it now rather than at demesne teardown; pipelines made from it keep working.
    #[object(destroy)]
    fn destroy(self) {}
}

pub(crate) struct BindGroupEntry {
    pub(crate) group: wg::WGPUBindGroup,
}
unsafe impl Send for BindGroupEntry {}

impl Drop for BindGroupEntry {
    fn drop(&mut self) {
        if !self.group.is_null() {
            unsafe { wg::wgpuBindGroupRelease(self.group) };
        }
    }
}

/// The resources a pass binds at one group index with SetBindGroup.
#[buckminster_object(prefix = render_bind_group, marker = crate::handle::BindGroup, access = crate::render::bind_group_children, scope = crate::render::DeviceScope, cs_class)]
impl BindGroupEntry {
    /// Creates a bind group.
    #[object(create(on = RenderDevice, name = create_bind_group))]
    fn create(
        ctx: BindGroupCtx<'_>,
        descriptor: RenderBindGroupDescriptor<'_>,
    ) -> Result<BindGroupEntry, FfiError> {
        const CALL: &str = "render_bind_group_create";
        let gpu = ctx.device.ready(CALL)?;
        let layout = resolve(
            ctx.bind_group_layouts,
            descriptor.layout,
            CALL,
            "bind group layout",
        )?
        .layout;
        let entries = descriptor
            .entries
            .iter()
            .map(|entry| {
                let buffer = match entry.buffer {
                    Some(rid) => resolve(ctx.buffers, rid, CALL, "buffer")?.buffer,
                    None => ptr::null_mut(),
                };
                let sampler = match entry.sampler {
                    Some(rid) => resolve(ctx.samplers, rid, CALL, "sampler")?.sampler,
                    None => ptr::null_mut(),
                };
                let view = match entry.texture_view {
                    Some(rid) => resolve(ctx.views, rid, CALL, "texture view")?.view,
                    None => ptr::null_mut(),
                };
                Ok(wg::WGPUBindGroupEntry {
                    nextInChain: ptr::null_mut(),
                    binding: entry.binding,
                    buffer,
                    offset: entry.offset,
                    // webgpu.h's WGPU_WHOLE_SIZE (UINT64_MAX), a macro bindgen leaves out.
                    size: entry.size.unwrap_or(u64::MAX),
                    sampler,
                    textureView: view,
                })
            })
            .collect::<Result<Vec<_>, FfiError>>()?;
        let raw = wg::WGPUBindGroupDescriptor {
            nextInChain: ptr::null_mut(),
            label: no_label(),
            layout,
            entryCount: entries.len(),
            entries: entries.as_ptr(),
        };
        let group = unsafe { wg::wgpuDeviceCreateBindGroup(gpu.device, &raw) };
        Ok(BindGroupEntry { group })
    }

    /// Destroys the bind group, releasing it now rather than at demesne teardown; passes that already set it keep it.
    #[object(destroy)]
    fn destroy(self) {}
}

pub(crate) struct SamplerEntry {
    pub(crate) sampler: wg::WGPUSampler,
}
unsafe impl Send for SamplerEntry {}

impl Drop for SamplerEntry {
    fn drop(&mut self) {
        if !self.sampler.is_null() {
            unsafe { wg::wgpuSamplerRelease(self.sampler) };
        }
    }
}

/// How a shader reads a texture: filtering and addressing.
#[buckminster_object(prefix = render_sampler, marker = crate::handle::Sampler, access = crate::render::sampler_children, scope = crate::render::DeviceScope, cs_class)]
impl SamplerEntry {
    /// Creates a sampler.
    #[object(create(on = RenderDevice, name = create_sampler))]
    fn create(
        ctx: DeviceCtx,
        descriptor: RenderSamplerDescriptor<'_>,
    ) -> Result<SamplerEntry, FfiError> {
        let gpu = ctx.ready("render_sampler_create")?;
        let raw = wg::WGPUSamplerDescriptor {
            nextInChain: ptr::null_mut(),
            label: no_label(),
            addressModeU: descriptor.address_mode_u.to_wgpu(),
            addressModeV: descriptor.address_mode_v.to_wgpu(),
            addressModeW: wg::WGPUAddressMode_WGPUAddressMode_ClampToEdge,
            magFilter: descriptor.mag_filter.to_wgpu(),
            minFilter: descriptor.min_filter.to_wgpu(),
            mipmapFilter: wg::WGPUMipmapFilterMode_WGPUMipmapFilterMode_Nearest,
            lodMinClamp: 0.0,
            lodMaxClamp: 32.0,
            compare: wg::WGPUCompareFunction_WGPUCompareFunction_Undefined,
            maxAnisotropy: 1,
        };
        let sampler = unsafe { wg::wgpuDeviceCreateSampler(gpu.device, &raw) };
        Ok(SamplerEntry { sampler })
    }

    /// Destroys the sampler, releasing it now rather than at demesne teardown; bind groups made with it keep working.
    #[object(destroy)]
    fn destroy(self) {}
}
