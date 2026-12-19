//! Workarounds for provider bugs, kept invisible to callers: each one keeps a WebGPU guarantee on a provider that breaks it, is armed per device when init reaches Ready, and has a WAITING.md entry naming the fix that retires it.

use std::ptr;

use buckminster_webgpu_sys::webgpu as wg;

use crate::resource::{Readback, RenderReadbackStatus};
use crate::vocab::{ClearKind, RenderTextureFormat, no_label, string_view};

/// The workarounds a demesne's device needs, decided once at Ready.
#[derive(Default)]
pub(crate) struct Workarounds {
    /// wgpu's D3D12 backend clears render targets through ClearRenderTargetView, which takes FLOAT[4], so a 32-bit integer clear that f32 can't hold lands on a neighbour. Armed when init's clear probe saw that happen. See WAITING.md "wgpu D3D12: integer clears go through f32".
    pub(crate) clear_draw: Option<ClearDraw>,
}

impl Workarounds {
    /// The workarounds init's probes asked for.
    pub(crate) fn new(device: wg::WGPUDevice, clear_draw: bool) -> Workarounds {
        Workarounds {
            clear_draw: clear_draw.then(|| ClearDraw::new(device)),
        }
    }
}

/// The value the clear probe clears to: the first integer f32 can't hold.
pub(crate) const CLEAR_PROBE_VALUE: u32 = 16_777_217;

/// Where the clear probe's readback stands.
pub(crate) enum ClearProbeOutcome {
    Pending,
    Read(u32),
    Failed(String),
}

/// What a clear probe's readback says about the provider.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(crate) enum ClearProbeVerdict {
    /// The clear came back exact: no workaround needed.
    Exact,
    /// The clear came back as an f32 neighbour: the provider clears through f32, so arm the clear draw.
    ThroughF32,
    /// Neither, so the probe itself went wrong (a rejected clear leaves zeroes) and proves nothing.
    Unexpected,
}

pub(crate) fn clear_probe_verdict(read: u32) -> ClearProbeVerdict {
    if read == CLEAR_PROBE_VALUE {
        ClearProbeVerdict::Exact
    } else if read == CLEAR_PROBE_VALUE - 1 || read == CLEAR_PROBE_VALUE + 1 {
        ClearProbeVerdict::ThroughF32
    } else {
        ClearProbeVerdict::Unexpected
    }
}

/// Init's check of whether the provider clears 32-bit integer targets exactly: a 1x1 R32Uint cleared to CLEAR_PROBE_VALUE and read back through the pump, since the browser can't wait on the GPU.
pub(crate) struct ClearProbe {
    texture: wg::WGPUTexture,
    readback: Readback,
}
// Raw wgpu handles; same justification as RenderCore.
unsafe impl Send for ClearProbe {}

impl Drop for ClearProbe {
    fn drop(&mut self) {
        unsafe { wg::wgpuTextureRelease(self.texture) };
    }
}

impl ClearProbe {
    pub(crate) fn start(device: wg::WGPUDevice, queue: wg::WGPUQueue) -> ClearProbe {
        let descriptor = wg::WGPUTextureDescriptor {
            nextInChain: ptr::null_mut(),
            label: string_view("rll: integer clear probe"),
            usage: wg::WGPUTextureUsage_RenderAttachment | wg::WGPUTextureUsage_CopySrc,
            dimension: wg::WGPUTextureDimension_WGPUTextureDimension_2D,
            size: wg::WGPUExtent3D {
                width: 1,
                height: 1,
                depthOrArrayLayers: 1,
            },
            format: RenderTextureFormat::R32Uint.to_wgpu(),
            mipLevelCount: 1,
            sampleCount: 1,
            viewFormatCount: 0,
            viewFormats: ptr::null(),
        };
        unsafe {
            let texture = wg::wgpuDeviceCreateTexture(device, &descriptor);
            let view = wg::wgpuTextureCreateView(texture, ptr::null());
            let attachment = wg::WGPURenderPassColorAttachment {
                nextInChain: ptr::null_mut(),
                view,
                depthSlice: wg::WGPU_DEPTH_SLICE_UNDEFINED,
                resolveTarget: ptr::null_mut(),
                loadOp: wg::WGPULoadOp_WGPULoadOp_Clear,
                storeOp: wg::WGPUStoreOp_WGPUStoreOp_Store,
                clearValue: wg::WGPUColor {
                    r: f64::from(CLEAR_PROBE_VALUE),
                    g: 0.0,
                    b: 0.0,
                    a: 0.0,
                },
            };
            let pass_descriptor = wg::WGPURenderPassDescriptor {
                nextInChain: ptr::null_mut(),
                label: no_label(),
                colorAttachmentCount: 1,
                colorAttachments: &attachment,
                depthStencilAttachment: ptr::null(),
                occlusionQuerySet: ptr::null_mut(),
                timestampWrites: ptr::null(),
            };
            let encoder = wg::wgpuDeviceCreateCommandEncoder(device, ptr::null());
            let pass = wg::wgpuCommandEncoderBeginRenderPass(encoder, &pass_descriptor);
            wg::wgpuRenderPassEncoderEnd(pass);
            wg::wgpuRenderPassEncoderRelease(pass);
            let commands = wg::wgpuCommandEncoderFinish(encoder, ptr::null());
            // Submitted ahead of the readback's copy on the same queue, so the copy sees the clear.
            wg::wgpuQueueSubmit(queue, 1, &commands);
            wg::wgpuCommandBufferRelease(commands);
            wg::wgpuCommandEncoderRelease(encoder);
            wg::wgpuTextureViewRelease(view);
            ClearProbe {
                texture,
                readback: Readback::start(device, queue, texture, 1, 1, 4),
            }
        }
    }

    pub(crate) fn outcome(&self) -> ClearProbeOutcome {
        match self.readback.status() {
            RenderReadbackStatus::Pending => ClearProbeOutcome::Pending,
            RenderReadbackStatus::Failed => ClearProbeOutcome::Failed(self.readback.failure()),
            RenderReadbackStatus::Ready => {
                let mut texel = [0u8; 4];
                match self.readback.copy_out(1, 1, 4, &mut texel) {
                    Ok(()) => ClearProbeOutcome::Read(u32::from_le_bytes(texel)),
                    Err(error) => ClearProbeOutcome::Failed(error.message),
                }
            }
        }
    }
}

// Every 32-bit integer format a color attachment can have, with its channel count.
const CLEAR_DRAW_FORMATS: [(RenderTextureFormat, usize); 6] = [
    (RenderTextureFormat::R32Uint, 1),
    (RenderTextureFormat::Rg32Uint, 2),
    (RenderTextureFormat::Rgba32Uint, 4),
    (RenderTextureFormat::R32Sint, 1),
    (RenderTextureFormat::Rg32Sint, 2),
    (RenderTextureFormat::Rgba32Sint, 4),
];

// A fullscreen triangle whose fragments write the exact 32 bits a channel clears to, carried by the draw itself with no buffer or bind group: the low bit as the first vertex (0 or 3) and the other 31 as the first instance. Not the whole value as the first instance, since a first instance of u32::MAX puts the draw's last instance past u32, which Metal's validation refuses.
const CLEAR_DRAW_WGSL: &str = r"
struct Varyings {
    @builtin(position) position: vec4<f32>,
    @location(0) @interpolate(flat) value: u32,
}

@vertex
fn vs(@builtin(vertex_index) vertex: u32, @builtin(instance_index) high: u32) -> Varyings {
    let corner_index = vertex % 3u;
    let corner = vec2<f32>(f32((corner_index << 1u) & 2u), f32(corner_index & 2u));
    var out: Varyings;
    out.position = vec4<f32>(corner * 2.0 - 1.0, 0.0, 1.0);
    out.value = (high << 1u) | (vertex / 3u);
    return out;
}

@fragment
fn fs_uint(in: Varyings) -> @location(0) vec4<u32> {
    return vec4<u32>(in.value);
}

@fragment
fn fs_sint(in: Varyings) -> @location(0) vec4<i32> {
    return vec4<i32>(bitcast<i32>(in.value));
}
";

struct FormatPipelines {
    format: RenderTextureFormat,
    // One per channel, each writing only that channel.
    channels: Vec<wg::WGPURenderPipeline>,
}

/// Exact integer clears by drawing: per 32-bit integer format, one pipeline per channel.
pub(crate) struct ClearDraw {
    formats: Vec<FormatPipelines>,
}
// Raw wgpu handles; same justification as RenderCore.
unsafe impl Send for ClearDraw {}

impl Drop for ClearDraw {
    fn drop(&mut self) {
        for pipeline in self.formats.iter().flat_map(|format| &format.channels) {
            unsafe { wg::wgpuRenderPipelineRelease(*pipeline) };
        }
    }
}

impl ClearDraw {
    pub(crate) fn new(device: wg::WGPUDevice) -> ClearDraw {
        let mut source = wg::WGPUShaderSourceWGSL {
            chain: wg::WGPUChainedStruct {
                next: ptr::null_mut(),
                sType: wg::WGPUSType_WGPUSType_ShaderSourceWGSL,
            },
            code: string_view(CLEAR_DRAW_WGSL),
        };
        let module_descriptor = wg::WGPUShaderModuleDescriptor {
            nextInChain: &raw mut source.chain,
            label: no_label(),
        };
        let module = unsafe { wg::wgpuDeviceCreateShaderModule(device, &module_descriptor) };
        let masks = [
            wg::WGPUColorWriteMask_Red,
            wg::WGPUColorWriteMask_Green,
            wg::WGPUColorWriteMask_Blue,
            wg::WGPUColorWriteMask_Alpha,
        ];
        let formats = CLEAR_DRAW_FORMATS
            .iter()
            .map(|&(format, channel_count)| {
                let entry_point = if format_is_sint(format) {
                    "fs_sint"
                } else {
                    "fs_uint"
                };
                let channels = masks[..channel_count]
                    .iter()
                    .map(|&mask| pipeline(device, module, format, entry_point, mask))
                    .collect();
                FormatPipelines { format, channels }
            })
            .collect();
        unsafe { wg::wgpuShaderModuleRelease(module) };
        ClearDraw { formats }
    }

    /// Records the exact clear: a pass on `view` alone that clears to zero, so texels the triangle misses would show rather than hold a near-miss, and then draws each channel's exact bits. The caller's own pass then loads the attachment.
    pub(crate) fn record(
        &self,
        encoder: wg::WGPUCommandEncoder,
        view: wg::WGPUTextureView,
        format: RenderTextureFormat,
        bits: [u32; 4],
    ) {
        let pipelines = &self
            .formats
            .iter()
            .find(|pipelines| pipelines.format == format)
            .expect("record is only called for formats clear_draw_needed accepts")
            .channels;
        let attachment = wg::WGPURenderPassColorAttachment {
            nextInChain: ptr::null_mut(),
            view,
            depthSlice: wg::WGPU_DEPTH_SLICE_UNDEFINED,
            resolveTarget: ptr::null_mut(),
            loadOp: wg::WGPULoadOp_WGPULoadOp_Clear,
            storeOp: wg::WGPUStoreOp_WGPUStoreOp_Store,
            clearValue: wg::WGPUColor {
                r: 0.0,
                g: 0.0,
                b: 0.0,
                a: 0.0,
            },
        };
        let descriptor = wg::WGPURenderPassDescriptor {
            nextInChain: ptr::null_mut(),
            // Named, since its validation errors surface in the caller's begin.
            label: string_view(
                "rll: exact integer clear (workaround for clears through f32, see WAITING.md)",
            ),
            colorAttachmentCount: 1,
            colorAttachments: &attachment,
            depthStencilAttachment: ptr::null(),
            occlusionQuerySet: ptr::null_mut(),
            timestampWrites: ptr::null(),
        };
        unsafe {
            let pass = wg::wgpuCommandEncoderBeginRenderPass(encoder, &descriptor);
            for (pipeline, value) in pipelines.iter().zip(bits) {
                wg::wgpuRenderPassEncoderSetPipeline(pass, *pipeline);
                wg::wgpuRenderPassEncoderDraw(pass, 3, 1, (value & 1) * 3, value >> 1);
            }
            wg::wgpuRenderPassEncoderEnd(pass);
            wg::wgpuRenderPassEncoderRelease(pass);
        }
    }
}

/// Whether a clear of `format` to `bits` (each channel's u32, or i32 as its two's-complement bits) needs drawing on a provider that clears through f32: the format has 32-bit integer channels and one of them holds a value f32 can't.
pub(crate) fn clear_draw_needed(format: RenderTextureFormat, bits: [u32; 4]) -> bool {
    let Some(&(_, channel_count)) = CLEAR_DRAW_FORMATS
        .iter()
        .find(|(candidate, _)| *candidate == format)
    else {
        return false;
    };
    let sint = format_is_sint(format);
    bits[..channel_count].iter().any(|&value| {
        if sint {
            let value = value as i32;
            f64::from(value as f32) != f64::from(value)
        } else {
            f64::from(value as f32) != f64::from(value)
        }
    })
}

fn format_is_sint(format: RenderTextureFormat) -> bool {
    format.clear_kind() == ClearKind::Sint
}

fn pipeline(
    device: wg::WGPUDevice,
    module: wg::WGPUShaderModule,
    format: RenderTextureFormat,
    entry_point: &str,
    mask: wg::WGPUColorWriteMask,
) -> wg::WGPURenderPipeline {
    let target = wg::WGPUColorTargetState {
        nextInChain: ptr::null_mut(),
        format: format.to_wgpu(),
        blend: ptr::null(),
        writeMask: mask,
    };
    let fragment = wg::WGPUFragmentState {
        nextInChain: ptr::null_mut(),
        module,
        entryPoint: string_view(entry_point),
        constantCount: 0,
        constants: ptr::null(),
        targetCount: 1,
        targets: &target,
    };
    let descriptor = wg::WGPURenderPipelineDescriptor {
        nextInChain: ptr::null_mut(),
        label: no_label(),
        // Null is WebGPU's `auto`: the shader binds nothing.
        layout: ptr::null_mut(),
        vertex: wg::WGPUVertexState {
            nextInChain: ptr::null_mut(),
            module,
            entryPoint: string_view("vs"),
            constantCount: 0,
            constants: ptr::null(),
            bufferCount: 0,
            buffers: ptr::null(),
        },
        primitive: wg::WGPUPrimitiveState {
            nextInChain: ptr::null_mut(),
            topology: wg::WGPUPrimitiveTopology_WGPUPrimitiveTopology_TriangleList,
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
        fragment: &fragment,
    };
    unsafe { wg::wgpuDeviceCreateRenderPipeline(device, &descriptor) }
}

#[cfg(test)]
mod tests {
    use super::*;

    // Only 32-bit integer formats with a channel f32 can't hold need drawing: 2^24 is the last integer f32 holds before odd ones drop out, both signs.
    #[buckminster_test_support::test]
    fn clear_draw_needed_only_past_f32() {
        let big = 16_777_217u32;
        let fits = 16_777_216u32;
        assert!(clear_draw_needed(
            RenderTextureFormat::R32Uint,
            [big, 0, 0, 0]
        ));
        assert!(!clear_draw_needed(
            RenderTextureFormat::R32Uint,
            [fits, 0, 0, 0]
        ));
        assert!(
            !clear_draw_needed(RenderTextureFormat::R32Uint, [0, big, big, big]),
            "channels the format lacks are ignored"
        );
        assert!(clear_draw_needed(
            RenderTextureFormat::Rg32Uint,
            [0, big, 0, 0]
        ));
        assert!(clear_draw_needed(
            RenderTextureFormat::Rgba32Uint,
            [0, 0, 0, u32::MAX]
        ));
        assert!(clear_draw_needed(
            RenderTextureFormat::R32Sint,
            [(-16_777_217i32) as u32, 0, 0, 0]
        ));
        assert!(!clear_draw_needed(
            RenderTextureFormat::R32Sint,
            [(-16_777_216i32) as u32, 0, 0, 0]
        ));
        assert!(
            !clear_draw_needed(RenderTextureFormat::R32Sint, [(-1i32) as u32, 0, 0, 0]),
            "-1 is u32::MAX as bits, but f32 holds it as an i32"
        );
        assert!(clear_draw_needed(
            RenderTextureFormat::Rgba32Sint,
            [0, 0, i32::MAX as u32, 0]
        ));
        assert!(
            !clear_draw_needed(RenderTextureFormat::Rgba16Uint, [u32::MAX; 4]),
            "16-bit channels always fit"
        );
        assert!(!clear_draw_needed(
            RenderTextureFormat::Rgba8Unorm,
            [big; 4]
        ));
    }
}
